using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Alcifra.Keys.Envelopes;

namespace Alcifra.Keys.Tests;

// Range decryption of a CMS envelope: the content key is unwrapped once, each requested plaintext range maps to the
// ciphertext blocks carrying it, and only those bytes are fetched and decrypted. Covers the two payload framings the
// product writes — raw file bytes (Messages files) and a base64 MIME part (sealed documents) — and both key kinds.
public sealed class EnvelopeRangeTests
{
    private static readonly string Fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");

    private static X509Certificate2 Certificate(string name) =>
        X509Certificate2.CreateFromPemFile(Path.Combine(Fixtures, $"{name}.pem"), Path.Combine(Fixtures, $"{name}.key"));

    private static byte[] Payload(int length)
    {
        var bytes = new byte[length];
        new Random(1337 + length).NextBytes(bytes);
        return bytes;
    }

    private static byte[] RawBodyMimePart(byte[] content, string newline = "\r\n")
    {
        var header = Encoding.ASCII.GetBytes(
            "Content-Type: video/mp4; name=\"clip.mp4\"" + newline +
            "Content-Disposition: attachment; filename=\"clip.mp4\"" + newline + newline);
        return [.. header, .. content];
    }

    private static byte[] SmimeMessage(
        byte[] cms, string newline = "\r\n", int lineLength = 76, bool trailingNewline = true, bool foldedContentType = false)
    {
        var contentType = foldedContentType
            ? "Content-Type: application/pkcs7-mime;" + newline +
              " smime-type=enveloped-data;" + newline +
              " name=\"smime.p7m\"" + newline
            : "Content-Type: application/pkcs7-mime; smime-type=enveloped-data; name=\"smime.p7m\"" + newline;
        var header = Encoding.ASCII.GetBytes(
            "MIME-Version: 1.0" + newline + contentType +
            "Content-Transfer-Encoding: base64" + newline +
            "Content-Disposition: attachment; filename=\"clip.mp4.p7m\"" + newline + newline);
        var base64 = Convert.ToBase64String(cms);
        var lines = new List<string>();
        for (var i = 0; i < base64.Length; i += lineLength)
        {
            lines.Add(base64.Substring(i, Math.Min(lineLength, base64.Length - i)));
        }

        var body = Encoding.ASCII.GetBytes(string.Join(newline, lines) + (trailingNewline && lines.Count > 0 ? newline : string.Empty));
        return [.. header, .. body];
    }

    private static byte[] MimePart(byte[] content, string newline = "\n", int lineLength = 76, bool trailingNewline = true)
    {
        var header = Encoding.ASCII.GetBytes(
            "Content-Type: video/mp4; name=\"clip.mp4\"" + newline +
            "Content-Transfer-Encoding: base64" + newline +
            "Content-Disposition: attachment; filename=\"clip.mp4\"" + newline + newline);
        var base64 = Convert.ToBase64String(content);
        var lines = new List<string>();
        for (var i = 0; i < base64.Length; i += lineLength)
        {
            lines.Add(base64.Substring(i, Math.Min(lineLength, base64.Length - i)));
        }

        var body = Encoding.ASCII.GetBytes(string.Join(newline, lines) + (trailingNewline && lines.Count > 0 ? newline : string.Empty));
        return [.. header, .. body];
    }

    private static async Task<(EnvelopeContentKey Opened, byte[] Prefix)> OpenKeyAsync(IRandomAccessSource source, IEnvelopeKey key)
    {
        var prefixLength = (int)Math.Min(source.Length, EnvelopeHeader.PrefixBytes);
        var prefix = await source.ReadAsync(0, prefixLength);
        Assert.NotNull(EnvelopeHeader.TryParse(prefix, source.Length));
        return (EnvelopeOpener.OpenContentKey(prefix, key), prefix);
    }

    private static async Task AssertReadsExactlyAsync(EnvelopeRangeReader reader, byte[] plaintext)
    {
        Assert.Equal(plaintext.LongLength, reader.Length);
        foreach (var (offset, length) in Ranges(plaintext.LongLength))
        {
            var expected = plaintext.AsSpan((int)offset, length).ToArray();
            var actual = await reader.ReadAsync(offset, length);
            Assert.Equal(expected, actual);
        }
    }

    private static IEnumerable<(long Offset, int Length)> Ranges(long length)
    {
        yield return (0, 0);
        if (length == 0)
        {
            yield break;
        }

        yield return (0, 1);
        yield return (0, (int)Math.Min(length, 4096));
        yield return (Math.Max(0, length - 1), 1);
        yield return (Math.Max(0, length - 5), (int)Math.Min(5, length));
        var middle = length / 2;
        yield return (middle, (int)Math.Min(4096, length - middle));
        yield return (length - Math.Min(length, 65536), (int)Math.Min(length, 65536));
    }

    [Theory]
    [InlineData("test-rsa", 0)]
    [InlineData("test-rsa", 17)]
    [InlineData("test-rsa", 100_000)]
    [InlineData("test-ec", 0)]
    [InlineData("test-ec", 3)]
    [InlineData("test-ec", 100_000)]
    public async Task A_messages_file_envelope_is_read_by_ranges_without_decrypting_it_whole(string certificate, int length)
    {
        var payload = Payload(length);
        using var cert = Certificate(certificate);
        var envelope = EnvelopeSealer.SealTo(payload, [cert]);
        var source = new MemorySource(envelope);
        using var key = new CertificateEnvelopeKey(cert);
        var (contentKey, prefix) = await OpenKeyAsync(source, key);
        using var opened = contentKey;
        using var reader = await EnvelopeRangeReader.OpenAsync(source, opened, EnvelopePayloadKind.Raw);
        Assert.Null(reader.MimeContentType);

        await AssertReadsExactlyAsync(reader, payload);
    }

    [Theory]
    [InlineData("test-rsa", 0)]
    [InlineData("test-rsa", 1)]
    [InlineData("test-rsa", 2)]
    [InlineData("test-rsa", 3)]
    [InlineData("test-rsa", 57)]
    [InlineData("test-rsa", 58)]
    [InlineData("test-rsa", 100_000)]
    [InlineData("test-ec", 76)]
    [InlineData("test-ec", 100_000)]
    public async Task A_sealed_document_envelope_is_read_by_ranges_through_its_mime_framing(string certificate, int length)
    {
        var payload = Payload(length);
        var mime = MimePart(payload);
        using var cert = Certificate(certificate);
        var envelope = EnvelopeSealer.SealTo(mime, [cert]);
        var source = new MemorySource(envelope);
        using var key = new CertificateEnvelopeKey(cert);
        var (contentKey, prefix) = await OpenKeyAsync(source, key);
        using var opened = contentKey;
        using var reader = await EnvelopeRangeReader.OpenAsync(source, opened, EnvelopePayloadKind.MimeBase64, prefix);
        Assert.Equal("video/mp4", reader.MimeContentType);

        await AssertReadsExactlyAsync(reader, payload);
    }

    [Theory]
    [InlineData(EnvelopePayloadKind.Raw)]
    [InlineData(EnvelopePayloadKind.MimeBase64)]
    public async Task Reading_a_small_range_fetches_only_a_slice_of_a_large_envelope(EnvelopePayloadKind kind)
    {
        var payload = Payload(512 * 1024);
        var inner = kind == EnvelopePayloadKind.Raw ? payload : MimePart(payload);
        using var cert = Certificate("test-rsa");
        var envelope = EnvelopeSealer.SealTo(inner, [cert]);
        var source = new MemorySource(envelope);
        using var key = new CertificateEnvelopeKey(cert);
        var (contentKey, prefix) = await OpenKeyAsync(source, key);
        using var opened = contentKey;
        using var reader = await EnvelopeRangeReader.OpenAsync(source, opened, kind, prefix);

        var actual = await reader.ReadAsync(200_000, 4096);

        Assert.Equal(payload.AsSpan(200_000, 4096).ToArray(), actual);
        Assert.True(source.Fetched < envelope.LongLength / 2, $"fetched {source.Fetched} of {envelope.LongLength} bytes");
        Assert.True(source.Fetched < 100_000, $"fetched {source.Fetched} bytes for a 4 KiB range");
    }

    [Fact]
    public void The_recipient_set_is_read_from_a_prefix_of_a_large_envelope()
    {
        using var cert = Certificate("test-rsa");
        var envelope = EnvelopeSealer.SealTo(Payload(512 * 1024), [cert]);
        var prefix = envelope.AsSpan(0, EnvelopeHeader.PrefixBytes).ToArray();

        var recipientInfos = EnvelopeHeader.RecipientInfosOf(prefix, envelope.LongLength);

        Assert.NotNull(recipientInfos);
        Assert.True(recipientInfos!.Length < prefix.Length);
        Assert.Equal(0x31, recipientInfos[0]);
        Assert.Null(EnvelopeHeader.RecipientInfosOf("not an envelope"u8.ToArray()));
    }

    [Theory]
    [InlineData("\n", 76, true)]
    [InlineData("\r\n", 76, true)]
    [InlineData("\n", 64, false)]
    [InlineData("\r\n", 64, false)]
    public async Task The_mime_line_layout_is_read_from_the_content(string newline, int lineLength, bool trailingNewline)
    {
        var payload = Payload(5000);
        using var cert = Certificate("test-rsa");
        var envelope = EnvelopeSealer.SealTo(MimePart(payload, newline, lineLength, trailingNewline), [cert]);
        var source = new MemorySource(envelope);
        using var key = new CertificateEnvelopeKey(cert);
        var (contentKey, prefix) = await OpenKeyAsync(source, key);
        using var opened = contentKey;
        using var reader = await EnvelopeRangeReader.OpenAsync(source, opened, EnvelopePayloadKind.MimeBase64, prefix);

        await AssertReadsExactlyAsync(reader, payload);
    }

    [Fact]
    public async Task An_envelope_addressed_to_several_keys_opens_its_content_key_with_either()
    {
        var payload = Payload(2048);
        using var rsa = Certificate("test-rsa");
        using var ec = Certificate("test-ec");
        var envelope = EnvelopeSealer.SealTo(payload, [rsa, ec]);
        var source = new MemorySource(envelope);

        foreach (var certificate in new[] { rsa, ec })
        {
            using var key = new CertificateEnvelopeKey(certificate);
            var (contentKey, prefix) = await OpenKeyAsync(source, key);
            using var opened = contentKey;
            using var reader = await EnvelopeRangeReader.OpenAsync(source, opened, EnvelopePayloadKind.Raw, prefix);
            Assert.Equal(payload, await reader.ReadAsync(0, payload.Length));
        }
    }

    [Fact]
    public async Task A_wrong_key_is_refused_before_it_is_unlocked()
    {
        using var addressee = Certificate("test-ec");
        using var stranger = Certificate("test-rsa");
        var envelope = EnvelopeSealer.SealTo(Payload(128), [addressee]);
        var source = new MemorySource(envelope);
        var key = new CountingKey(stranger);
        var prefix = await source.ReadAsync(0, (int)Math.Min(source.Length, EnvelopeHeader.PrefixBytes));

        Assert.Throws<EnvelopeException>(() => EnvelopeOpener.OpenContentKey(prefix, key));
        Assert.Equal(0, key.Unlocks);
    }

    [Fact]
    public async Task A_piv_card_opens_the_content_key_once_and_then_only_decrypts_in_software()
    {
        var payload = Payload(4096);
        var withPrivateKey = Certificate("test-rsa");
        var card = new FakePivCard(X509CertificateLoader.LoadCertificate(withPrivateKey.RawData), withPrivateKey.GetRSAPrivateKey());
        var envelope = EnvelopeSealer.SealTo(payload, [X509CertificateLoader.LoadCertificate(withPrivateKey.RawData)]);
        var source = new MemorySource(envelope);
        var prefix = await source.ReadAsync(0, (int)Math.Min(source.Length, EnvelopeHeader.PrefixBytes));
        using var key = new PivEnvelopeKey(card, "123456");
        using var opened = EnvelopeOpener.OpenContentKey(prefix, key);
        Assert.Equal(1, card.PinAttempts);
        using var reader = await EnvelopeRangeReader.OpenAsync(source, opened, EnvelopePayloadKind.Raw);

        Assert.Equal(payload, await reader.ReadAsync(0, payload.Length));
        Assert.Equal(1, card.PinAttempts);
    }

    [Fact]
    public async Task A_damaged_or_truncated_header_declines_range_opening()
    {
        using var cert = Certificate("test-rsa");
        var envelope = EnvelopeSealer.SealTo(Payload(1000), [cert]);

        Assert.Null(EnvelopeHeader.TryParse("not an envelope"u8.ToArray()));
        Assert.Null(EnvelopeHeader.TryParse(envelope.AsSpan(0, 20).ToArray(), envelope.Length));

        var prefix = await new MemorySource(envelope).ReadAsync(0, (int)Math.Min(envelope.Length, EnvelopeHeader.PrefixBytes));
        using var key = new CertificateEnvelopeKey(cert);
        using var opened = EnvelopeOpener.OpenContentKey(prefix, key);
        var source = new MemorySource(envelope);
        Assert.Throws<EnvelopeRangeUnsupportedException>(() =>
            EnvelopeRangeReader.OpenAsync(source, opened, EnvelopePayloadKind.MimeBase64).GetAwaiter().GetResult());
    }

    [Fact]
    public async Task A_mime_payload_that_is_not_base64_declines_range_opening()
    {
        var notBase64 = Encoding.ASCII.GetBytes("Content-Transfer-Encoding: quoted-printable\n\nhello=20world\n");
        using var cert = Certificate("test-rsa");
        var envelope = EnvelopeSealer.SealTo(notBase64, [cert]);
        var source = new MemorySource(envelope);
        using var key = new CertificateEnvelopeKey(cert);
        var (contentKey, prefix) = await OpenKeyAsync(source, key);
        using var opened = contentKey;

        await Assert.ThrowsAsync<EnvelopeRangeUnsupportedException>(() =>
            EnvelopeRangeReader.OpenAsync(source, opened, EnvelopePayloadKind.MimeBase64, prefix));
    }

    [Fact]
    public async Task A_disposed_reader_overwrites_its_key_and_refuses_reads()
    {
        using var cert = Certificate("test-rsa");
        var envelope = EnvelopeSealer.SealTo(Payload(64), [cert]);
        var source = new MemorySource(envelope);
        using var key = new CertificateEnvelopeKey(cert);
        var (contentKey, prefix) = await OpenKeyAsync(source, key);
        using var opened = contentKey;
        var reader = await EnvelopeRangeReader.OpenAsync(source, opened, EnvelopePayloadKind.Raw);

        reader.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => reader.ReadAsync(0, 1));
        opened.Dispose();
        Assert.All(opened.Key, value => Assert.Equal(0, value));
    }

    [Theory]
    [InlineData("test-rsa", 0)]
    [InlineData("test-rsa", 17)]
    [InlineData("test-rsa", 100_000)]
    [InlineData("test-ec", 100_000)]
    public async Task A_raw_body_mime_payload_is_read_by_ranges(string certificate, int length)
    {
        var payload = Payload(length);
        var inner = RawBodyMimePart(payload);
        using var cert = Certificate(certificate);
        var envelope = EnvelopeSealer.SealTo(inner, [cert]);
        var source = new MemorySource(envelope);
        using var key = new CertificateEnvelopeKey(cert);
        var (contentKey, prefix) = await OpenKeyAsync(source, key);
        using var opened = contentKey;
        using var reader = await EnvelopeRangeReader.OpenAsync(source, opened, EnvelopePayloadKind.MimeBase64, prefix);
        Assert.Equal("video/mp4", reader.MimeContentType);

        await AssertReadsExactlyAsync(reader, payload);
    }

    [Theory]
    [InlineData("test-rsa", 0)]
    [InlineData("test-rsa", 17)]
    [InlineData("test-rsa", 100_000)]
    [InlineData("test-ec", 100_000)]
    public async Task A_strict_service_shaped_smime_envelope_is_read_by_ranges(string certificate, int length)
    {
        var payload = Payload(length);
        using var cert = Certificate(certificate);
        var cms = EnvelopeSealer.SealTo(RawBodyMimePart(payload), [cert]);
        var source = new MemorySource(SmimeMessage(cms));
        var prepared = await PreparedAsync(source);
        using var key = new CertificateEnvelopeKey(cert);
        Assert.True(prepared.IsSmime);
        Assert.NotNull(EnvelopeHeader.TryParse(prepared.Prefix, prepared.Cms.Length));
        using var opened = EnvelopeOpener.OpenContentKey(prepared.Prefix, key);
        using var reader = await EnvelopeRangeReader.OpenAsync(
            prepared.Cms, opened, EnvelopePayloadKind.MimeBase64, prepared.Prefix);
        Assert.Equal("video/mp4", reader.MimeContentType);

        await AssertReadsExactlyAsync(reader, payload);
    }

    [Theory]
    [InlineData("test-rsa", 100_000)]
    [InlineData("test-ec", 100_000)]
    public async Task A_strict_local_shaped_smime_envelope_with_base64_mime_is_read_by_ranges(string certificate, int length)
    {
        var payload = Payload(length);
        using var cert = Certificate(certificate);
        var cms = EnvelopeSealer.SealTo(MimePart(payload, "\r\n", 76), [cert]);
        var source = new MemorySource(SmimeMessage(cms));
        var prepared = await PreparedAsync(source);
        using var key = new CertificateEnvelopeKey(cert);
        using var opened = EnvelopeOpener.OpenContentKey(prepared.Prefix, key);
        using var reader = await EnvelopeRangeReader.OpenAsync(
            prepared.Cms, opened, EnvelopePayloadKind.MimeBase64, prepared.Prefix);
        Assert.Equal("video/mp4", reader.MimeContentType);

        await AssertReadsExactlyAsync(reader, payload);
    }

    [Theory]
    [InlineData("\n", 76, true, false)]
    [InlineData("\r\n", 76, true, true)]
    [InlineData("\n", 64, false, false)]
    [InlineData("\r\n", 64, false, true)]
    public async Task The_smime_outer_line_layout_is_read_from_the_content(
        string newline, int lineLength, bool trailingNewline, bool foldedContentType)
    {
        var payload = Payload(5000);
        using var cert = Certificate("test-rsa");
        var cms = EnvelopeSealer.SealTo(RawBodyMimePart(payload, newline), [cert]);
        var source = new MemorySource(SmimeMessage(cms, newline, lineLength, trailingNewline, foldedContentType));
        var prepared = await PreparedAsync(source);
        using var key = new CertificateEnvelopeKey(cert);
        using var opened = EnvelopeOpener.OpenContentKey(prepared.Prefix, key);
        using var reader = await EnvelopeRangeReader.OpenAsync(
            prepared.Cms, opened, EnvelopePayloadKind.MimeBase64, prepared.Prefix);

        await AssertReadsExactlyAsync(reader, payload);
    }

    [Fact]
    public async Task A_small_range_of_a_large_smime_envelope_fetches_only_a_slice()
    {
        var payload = Payload(512 * 1024);
        using var cert = Certificate("test-rsa");
        var cms = EnvelopeSealer.SealTo(RawBodyMimePart(payload), [cert]);
        var smime = SmimeMessage(cms);
        var source = new MemorySource(smime);
        var prepared = await PreparedAsync(source);
        using var key = new CertificateEnvelopeKey(cert);
        using var opened = EnvelopeOpener.OpenContentKey(prepared.Prefix, key);
        using var reader = await EnvelopeRangeReader.OpenAsync(
            prepared.Cms, opened, EnvelopePayloadKind.MimeBase64, prepared.Prefix);

        var actual = await reader.ReadAsync(200_000, 4096);

        Assert.Equal(payload.AsSpan(200_000, 4096).ToArray(), actual);
        Assert.True(source.Fetched < smime.LongLength / 2, $"fetched {source.Fetched} of {smime.LongLength} bytes");
        Assert.True(source.Fetched < 250_000, $"fetched {source.Fetched} bytes for a 4 KiB range");
    }

    [Fact]
    public async Task A_bare_cms_envelope_is_prepared_as_itself()
    {
        using var cert = Certificate("test-rsa");
        var envelope = EnvelopeSealer.SealTo(Payload(1000), [cert]);
        var source = new MemorySource(envelope);

        var prepared = await PreparedAsync(source);

        Assert.False(prepared.IsSmime);
        Assert.Same(source, prepared.Cms);
        Assert.Equal(envelope.AsSpan(0, Math.Min(envelope.Length, EnvelopeHeader.PrefixBytes)).ToArray(), prepared.Prefix);
    }

    [Fact]
    public async Task A_non_base64_smime_body_declines_range_preparation()
    {
        using var cert = Certificate("test-rsa");
        var cms = EnvelopeSealer.SealTo(Payload(100), [cert]);
        var message = Encoding.ASCII.GetBytes(
            "Content-Type: application/pkcs7-mime; smime-type=enveloped-data\r\n" +
            "Content-Transfer-Encoding: 8bit\r\n\r\n" + Encoding.Latin1.GetString(cms));

        await Assert.ThrowsAsync<EnvelopeRangeUnsupportedException>(() =>
            EnvelopeRangeSource.PrepareAsync(new MemorySource(message)));
    }

    private static async Task<EnvelopeRangeSource> PreparedAsync(MemorySource source) =>
        await EnvelopeRangeSource.PrepareAsync(source);

    private sealed class MemorySource(byte[] content) : IRandomAccessSource
    {
        public long Length => content.LongLength;

        public long Fetched { get; private set; }

        public Task<byte[]> ReadAsync(long offset, int length, CancellationToken cancellationToken = default)
        {
            Fetched += length;
            return Task.FromResult(content.AsSpan((int)offset, length).ToArray());
        }
    }

    private sealed class CountingKey(X509Certificate2 certificate) : IEnvelopeKey, IDisposable
    {
        public X509Certificate2 Certificate { get; } = X509CertificateLoader.LoadCertificate(certificate.RawData);

        public int Unlocks { get; private set; }

        public void Unlock() => Unlocks++;

        public byte[] Agree(byte[] originatorPoint) => throw new InvalidOperationException("not reached");

        public byte[] Decrypt(byte[] encryptedKey, RSAEncryptionPadding padding) => throw new InvalidOperationException("not reached");

        public void Dispose() => Certificate.Dispose();
    }
}

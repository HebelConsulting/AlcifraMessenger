using Alcifra.Keys.Envelopes;

namespace Alcifra.Keys.Tests;

// The HKDF-SHA256 the RFC 8418 recipients derive their key-encryption key with (core #1905), pinned to RFC 5869's
// test vectors: the derivation is hand-rolled over the platform's HMAC like the X9.63 KDF beside it, so its own
// document is the oracle — not the implementation that will consume it.
public class HkdfTests
{
    private static byte[] Hex(string text) => Convert.FromHexString(text.Replace(" ", string.Empty, StringComparison.Ordinal));

    [Fact]
    public void RFC_5869_A1_basic_vector()
    {
        var okm = KeyAgreement.HkdfSha256(
            ikm: Hex("0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b"),
            salt: Hex("000102030405060708090a0b0c"),
            info: Hex("f0f1f2f3f4f5f6f7f8f9"),
            length: 42);

        Assert.Equal(
            Hex("3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865"),
            okm);
    }

    [Fact]
    public void RFC_5869_A2_longer_inputs()
    {
        var okm = KeyAgreement.HkdfSha256(
            ikm: Hex("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f"
                + "202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f"
                + "404142434445464748494a4b4c4d4e4f"),
            salt: Hex("606162636465666768696a6b6c6d6e6f707172737475767778797a7b7c7d7e7f"
                + "808182838485868788898a8b8c8d8e8f909192939495969798999a9b9c9d9e9f"
                + "a0a1a2a3a4a5a6a7a8a9aaabacadaeaf"),
            info: Hex("b0b1b2b3b4b5b6b7b8b9babbbcbdbebfc0c1c2c3c4c5c6c7c8c9cacbcccdcecf"
                + "d0d1d2d3d4d5d6d7d8d9dadbdcdddedfe0e1e2e3e4e5e6e7e8e9eaebecedeeef"
                + "f0f1f2f3f4f5f6f7f8f9fafbfcfdfeff"),
            length: 82);

        Assert.Equal(
            Hex("b11e398dc80327a1c8e7f78c596a49344f012eda2d4efad8a050cc4c19afa97c"
                + "59045a99cac7827271cb41c65e590e09da3275600c2f09b8367793a9aca3db71"
                + "cc30c58179ec3e87c14c01d5c1f3434f1d87"),
            okm);
    }

    [Fact]
    public void RFC_5869_A3_zero_length_salt_and_info()
    {
        // RFC 8418's own shape when no ukm is present: salt absent (HashLen zero bytes — the empty HMAC key is the
        // same padding), and the shared info is what the envelope names — the vector pins the salt half.
        var okm = KeyAgreement.HkdfSha256(
            ikm: Hex("0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b"),
            salt: null,
            info: [],
            length: 42);

        Assert.Equal(
            Hex("8da4e775a563c18f715f802a063c5a31b8a11f5c5ee1879ec3454e5f3c738d2d9d201395faa4b61a96c8"),
            okm);
    }
}

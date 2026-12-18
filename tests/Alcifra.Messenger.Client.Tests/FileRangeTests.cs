using System.Net;
using System.Net.Http.Headers;
using Alcifra.Messenger.Client.Api;

namespace Alcifra.Messenger.Client.Tests;

// Opening a sent file for range decryption (#2316): the API resolves the file link to a presigned store address and
// returns a ranged source only when that address answers byte ranges; an address served whole (strict, at-rest
// encrypted) stays null so the caller downloads it whole.
public sealed class FileRangeTests
{
    private static Message FileMessage()
    {
        var documentId = Guid.NewGuid();
        return new Message
        {
            Files = [new MessageFile { DocumentId = documentId, Links = [new Link("content", $"/api/messenger/conversations/{Guid.NewGuid()}/files/{documentId}", "GET")] }],
        };
    }

    [Fact]
    public async Task A_redirect_to_ranged_storage_returns_a_ranged_source()
    {
        var data = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
        var apiHandler = new StubHandler(request => request.RequestUri!.AbsolutePath.Contains("/files/", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://store.test/object?signature=x") } }
            : throw new InvalidOperationException($"Unexpected API request {request.RequestUri}"));
        var storageHandler = new StubHandler(request => RangeAnswer(request, data));
        var api = new MessengerApi(
            new HttpClient(apiHandler) { BaseAddress = new Uri("https://api.test") },
            new HttpClient(storageHandler));

        var source = await api.OpenFileSourceAsync(FileMessage(), 0);

        Assert.NotNull(source);
        Assert.Equal(data.LongLength, source!.Length);
        Assert.Equal(data.AsSpan(40, 17).ToArray(), await source.ReadAsync(40, 17));
        Assert.All(storageHandler.Requests, request => Assert.Single(request.Headers.Range!.Ranges));
    }

    [Fact]
    public async Task A_store_that_answers_the_whole_file_is_declined_so_the_caller_keeps_the_whole_path()
    {
        var data = new byte[100];
        var apiHandler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("https://api.test/api/encrypted-content?t=token") },
        });
        var storageHandler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(data),
        });
        var api = new MessengerApi(
            new HttpClient(apiHandler) { BaseAddress = new Uri("https://api.test") },
            new HttpClient(storageHandler));

        Assert.Null(await api.OpenFileSourceAsync(FileMessage(), 0));
    }

    [Fact]
    public async Task An_error_while_resolving_the_file_is_declined_not_thrown()
    {
        var apiHandler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Conflict));
        var api = new MessengerApi(new HttpClient(apiHandler) { BaseAddress = new Uri("https://api.test") });

        Assert.Null(await api.OpenFileSourceAsync(FileMessage(), 0));
    }

    private static HttpResponseMessage RangeAnswer(HttpRequestMessage request, byte[] data)
    {
        var range = request.Headers.Range?.Ranges.Single();
        var from = range?.From ?? 0;
        var to = range?.To ?? data.Length - 1;
        var slice = data.AsSpan((int)from, (int)(to - from + 1)).ToArray();
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(slice) };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, data.LongLength);
        return response;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }
}

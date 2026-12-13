using System.IO;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using hotjob.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Net.Http.Headers;

namespace hotjob.Tests.CommonTests;

/// <summary>RED: unhandled exceptions on /api must come back as JSON, never the HTML error page.</summary>
public sealed class ApiExceptionHandlerTests
{
    [Theory]
    [InlineData("/api/employer/jobs", true)]
    [InlineData("/", false)]
    [InlineData("/api-healthz", false)]
    public async Task Handle_OnlyJsonReturnsApiEnvelope(string path, bool handled)
    {
        var handler = new ApiExceptionHandler(NullLogger<ApiExceptionHandler>.Instance);
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();

        await handler.TryHandleAsync(context, new InvalidOperationException("boom"), CancellationToken.None);

        context.Response.Body.Seek(0, SeekOrigin.Begin);
        var body = await new StreamReader(context.Response.Body, Encoding.UTF8).ReadToEndAsync();

        if (!handled)
        {
            Assert.Equal(0, body.Length);
            return;
        }

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        var json = JsonDocument.Parse(body).RootElement;
        Assert.False(json.GetProperty("success").GetBoolean());
        Assert.Equal("An unexpected error occurred.", json.GetProperty("errors")[0].GetString());
    }

    [Fact]
    public async Task Handle_ResponseAlreadyStarted_ReturnsFalseAndLeavesResponseUnchanged()
    {
        var handler = new ApiExceptionHandler(NullLogger<ApiExceptionHandler>.Instance);
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/employer/jobs";
        var memory = new MemoryStream();
        var feature = new StartedResponseFeature(memory);
        context.Features.Set<IHttpResponseFeature>(feature);
        context.Features.Set<IHttpResponseBodyFeature>(feature);
        context.Response.Body = memory;
        await memory.WriteAsync(Encoding.UTF8.GetBytes("partial"));
        Assert.True(context.Response.HasStarted);

        var handled = await handler.TryHandleAsync(context, new InvalidOperationException("boom"), CancellationToken.None);

        Assert.False(handled);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        Assert.Equal("partial", await new StreamReader(context.Response.Body, Encoding.UTF8).ReadToEndAsync());
    }

    /// <summary>DefaultHttpContext never flips HasStarted, so supply a started body feature directly.</summary>
    private sealed class StartedResponseFeature(Stream stream) : IHttpResponseFeature, IHttpResponseBodyFeature
    {
        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();
        public Stream Body { get; set; } = stream;
        public bool HasStarted => true;
        public int StatusCode { get; set; } = StatusCodes.Status200OK;
        public string? ReasonPhrase { get; set; }
        public PipeWriter Writer => PipeWriter.Create(stream);
        public Stream Stream { get => Body; set => Body = value; }
        public void OnStarting(Func<object, Task>? callback, object? state) { }
        public void OnCompleted(Func<object, Task>? callback, object? state) { }
        public void DisableBuffering() { }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendFileAsync(string fileName, long offset, long? count, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CompleteAsync() => Task.CompletedTask;
        public void Abort() { }
    }
}

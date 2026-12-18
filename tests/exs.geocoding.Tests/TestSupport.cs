using System.Net;
using System.Text;
using Xunit;
using Microsoft.Extensions.Logging;

namespace exs.Geocoding.Tests;

/// <summary>Answers requests from a function and keeps them; nothing touches the network.</summary>
internal sealed class FakeHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> mRespond;
    public List<Uri> Requests { get; } = new();

    public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => mRespond = respond;

    public static FakeHandler Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(_ => Reply(body, status));
    public static FakeHandler Fixture(string path) => Json(Fixtures.Load(path));
    public static FakeHandler Throwing(Exception exception) => new(_ => throw exception);

    public static HttpResponseMessage Reply(string body, HttpStatusCode status = HttpStatusCode.OK, string contentType = "application/json") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, contentType) };

    public Uri Last => Requests[^1];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request.RequestUri!);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(mRespond(request));
    }

    public HttpClient Client() => new(this);
}

internal static class Fixtures
{
    public static string Load(string relativePath) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", relativePath), Encoding.UTF8);
}

/// <summary>Collects every log line (all levels, with the structured values) as text, for the test that no key is ever logged.</summary>
internal sealed class ListLoggerFactory : ILoggerFactory
{
    public List<string> Lines { get; } = new();
    private readonly object mLock = new();

    public ILogger CreateLogger(string categoryName) => new ListLogger(this, categoryName);
    public void AddProvider(ILoggerProvider provider) { }
    public void Dispose() { }

    internal void Add(string line) { lock (mLock) Lines.Add(line); }

    public string All() { lock (mLock) return string.Join("\n", Lines); }

    private sealed class ListLogger : ILogger
    {
        private readonly ListLoggerFactory mOwner;
        private readonly string mCategory;
        public ListLogger(ListLoggerFactory owner, string category) { mOwner = owner; mCategory = category; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = $"{logLevel} {mCategory}: {formatter(state, exception)}";
            if (exception != null) text += " | " + exception;
            // the structured values too: a key hidden in a template argument is as bad as one in the message
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs) text += " | " + string.Join(", ", pairs.Select(p => $"{p.Key}={p.Value}"));
            mOwner.Add(text);
        }
    }
}

internal static class TestToken
{
    /// <summary>The token of the running test (xUnit1051): the run can cancel it.</summary>
    public static CancellationToken Ct => TestContext.Current.CancellationToken;
}

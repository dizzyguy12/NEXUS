namespace Nexus.Tests.Unit;

using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using Nexus.Core.Security;
using Nexus.Core.Settings;

/// <summary>Serves a fixed sequence of canned HTTP responses and records what was asked for.</summary>
internal sealed class ScriptedHttpHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();
    private Func<HttpRequestMessage, HttpResponseMessage>? _fallback;

    /// <summary>Every request URI this handler saw, in order.</summary>
    public List<Uri> Requests { get; } = [];

    /// <summary>Queues one response.</summary>
    public ScriptedHttpHandler Then(Func<HttpRequestMessage, HttpResponseMessage> response)
    {
        _responses.Enqueue(response);
        return this;
    }

    /// <summary>Queues a JSON body with a status code.</summary>
    public ScriptedHttpHandler ThenJson(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        Then(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });

    /// <summary>Queues a non-JSON body, such as a captive portal or proxy page.</summary>
    public ScriptedHttpHandler ThenHtml(string html, HttpStatusCode status = HttpStatusCode.OK) =>
        Then(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(html, Encoding.UTF8, "text/html"),
        });

    /// <summary>Queues a transport failure.</summary>
    public ScriptedHttpHandler ThenFails(string message = "Connection refused") =>
        Then(_ => throw new HttpRequestException(message));

    /// <summary>Answers every further request the same way.</summary>
    public ScriptedHttpHandler Always(Func<HttpRequestMessage, HttpResponseMessage> response)
    {
        _fallback = response;
        return this;
    }

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (request.RequestUri is not null)
        {
            Requests.Add(request.RequestUri);
        }

        var next = _responses.Count > 0
            ? _responses.Dequeue()
            : _fallback ?? (_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        return Task.FromResult(next(request));
    }
}

/// <summary>Hands out clients over one handler, the way the app's factory does.</summary>
internal sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    /// <inheritdoc />
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

/// <summary>In-memory settings, so a test never touches the user's real configuration.</summary>
internal sealed class StubSettingsService(NexusSettings settings) : ISettingsService
{
    /// <inheritdoc />
    public NexusSettings Current { get; private set; } = settings;

    /// <inheritdoc />
    public IReadOnlyList<SettingsIssue> LoadIssues => [];

    /// <inheritdoc />
    public event EventHandler<SettingsChangedEventArgs>? Changed;

    /// <inheritdoc />
    public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <inheritdoc />
    public Task SaveAsync(NexusSettings settings, CancellationToken cancellationToken = default)
    {
        var previous = Current;
        Current = settings;
        Changed?.Invoke(this, new SettingsChangedEventArgs(previous, Current));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task UpdateAsync(Action<NexusSettings> edit, CancellationToken cancellationToken = default)
    {
        var previous = Current.Clone();
        edit(Current);
        Changed?.Invoke(this, new SettingsChangedEventArgs(previous, Current));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ResetAsync(bool keepOnboarding = true, CancellationToken cancellationToken = default)
    {
        Current = new NexusSettings();
        return Task.CompletedTask;
    }
}

/// <summary>Secret store backed by a dictionary rather than DPAPI.</summary>
internal sealed class StubSecretStore : ISecretStore
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public string? Get(string key) => _values.TryGetValue(key, out var value) ? value : null;

    /// <inheritdoc />
    public void Set(string key, string value) => _values[key] = value;

    /// <inheritdoc />
    public void Remove(string key) => _values.Remove(key);

    /// <inheritdoc />
    public bool Has(string key) => _values.ContainsKey(key);

    /// <inheritdoc />
    public void Clear() => _values.Clear();
}

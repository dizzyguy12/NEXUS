# Provider SDK

NEXUS providers implement `ISearchProvider` from `src/Nexus.Core/Providers/ISearchProvider.cs`.

The V1 SDK is an internal contract. It is designed for clean provider modularity and sample providers, not arbitrary unsigned third-party DLL loading.

## Lifecycle

Providers are constructed by dependency injection at startup. The search orchestrator calls:

- `RefreshStatusAsync` on startup, settings changes, and manual refresh.
- `CanHandle` before dispatching a request.
- `SearchAsync` with a cancellation token and provider timeout.

A provider failure must return a `ProviderResponse` with a plain message whenever practical. Ordinary provider outages must not throw through the whole search.

## Descriptor

Each provider exposes:

- stable `Id`
- display name
- short description
- remote/local flag
- credential requirement flag
- supported `ResultKind` values

The UI uses this descriptor for source filters, source status, diagnostics, and result badges.

## Search Requests

`SearchRequest` contains the parsed `SearchQuery`, selected `SearchMode`, result limits, offline state, excluded source IDs, and provider timeout.

Providers must respect cancellation. Remote providers should avoid work when `IsInteractive` is true unless settings explicitly allow remote search while typing.

## Result Normalization

Providers return normalized `SearchResult` values. Do not leak provider-native payloads into the UI. Fill:

- `Id`, `SourceId`, `SourceName`
- `Title`, `Subtitle`, `Snippet`
- `Kind`, `Location`, `Extension`
- score fields
- `Capabilities`
- metadata values safe for display and storage

Credentials, cookies, and private response headers must never be placed in results.

## Health Checks

`ProviderStatus` reports:

- health (`Ready`, `Disabled`, `NotConfigured`, `Offline`, `RateLimited`, `Unauthorized`, `Error`)
- plain-language message
- last success/attempt timestamps when known
- technical error detail for diagnostics only

Never invent quotas or latency values. Only show values measured by the provider.

## Settings

Non-secret settings live in `NexusSettings`. Secrets live behind `ISecretStore` and are currently protected by Windows DPAPI.

Provider options should be documented and validated. A bad provider setting should disable or degrade that provider, not block local startup.

## Previews And Actions

Preview support is provided through `IPreviewService`/`IPreviewProvider`, not through search providers today. A provider can still set `Preview` and metadata hints on `SearchResult`.

Actions are capability-driven through `ResultCapabilities`. Do not expose actions that cannot work for that result.

## Sample Local Provider Shape

```csharp
public sealed class DemoLocalProvider : ISearchProvider
{
    public ProviderDescriptor Descriptor { get; } = new(
        "demo",
        "Demo Local",
        "Searches a local demo list.",
        IsRemote: false,
        RequiresCredentials: false,
        SupportedKinds: new HashSet<ResultKind> { ResultKind.Document });

    public ProviderStatus Status { get; private set; } = new(ProviderHealth.Ready, "Ready");

    public bool CanHandle(SearchRequest request) => !request.Query.IsEmpty;

    public Task RefreshStatusAsync(CancellationToken cancellationToken)
    {
        Status = new ProviderStatus(ProviderHealth.Ready, "Ready", LastAttemptUtc: DateTimeOffset.UtcNow);
        return Task.CompletedTask;
    }

    public Task<ProviderResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        var results = new List<SearchResult>();
        // Build normalized SearchResult rows here.
        return Task.FromResult(ProviderResponse.Success(
            Descriptor.Id,
            Descriptor.DisplayName,
            results,
            TimeSpan.Zero));
    }
}
```

Register the provider in `App.xaml.cs` by adding it to DI and to the `IEnumerable<ISearchProvider>` list.

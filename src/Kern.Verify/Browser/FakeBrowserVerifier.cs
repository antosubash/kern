namespace Kern.Verify.Browser;

/// <summary>
/// Deterministic in-memory <see cref="IBrowserVerifier"/> fake for unit and contract tests (Rule 19).
/// </summary>
public sealed class FakeBrowserVerifier : IBrowserVerifier
{
    private readonly List<(Uri BaseUrl, BrowserCheckRequest Request)> _recordedRequests = [];
    private readonly Func<Uri, BrowserCheckRequest, BrowserCheckResult>? _handler;

    public FakeBrowserVerifier(Func<Uri, BrowserCheckRequest, BrowserCheckResult>? handler = null)
    {
        _handler = handler;
    }

    public IReadOnlyList<(Uri BaseUrl, BrowserCheckRequest Request)> RecordedRequests => _recordedRequests;

    public Task<BrowserCheckResult> CheckPageAsync(
        Uri baseUrl,
        BrowserCheckRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        _recordedRequests.Add((baseUrl, request));

        if (_handler is not null)
        {
            return Task.FromResult(_handler(baseUrl, request));
        }

        return Task.FromResult(BrowserCheckResult.Success(
            200,
            $"Fake browser verified '{request.Path}' ({request.Viewport}, {request.ColorScheme})."));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

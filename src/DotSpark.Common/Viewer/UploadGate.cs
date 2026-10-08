namespace DotSpark.Viewer;

internal sealed class UploadGate(TimeSpan interval, TimeSpan backoff)
{
    private DateTimeOffset _lastUpload;
    private DateTimeOffset? _pausedUntil;

    public bool IsDue(DateTimeOffset now) =>
        (_pausedUntil is null || now >= _pausedUntil) && now - _lastUpload >= interval;

    public void MarkUploaded(DateTimeOffset now)
    {
        _lastUpload = now;
        _pausedUntil = null;
    }

    public void MarkThrottled(DateTimeOffset now) => _pausedUntil = now + backoff;

    public DateTimeOffset? PausedUntil => _pausedUntil;
}

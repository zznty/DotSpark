namespace DotSpark;

internal static class TimeExtensions
{
    extension(Math)
    {
        internal static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
        internal static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
        internal static TimeSpan NonNegative(TimeSpan value) => value > TimeSpan.Zero ? value : TimeSpan.Zero;
        internal static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
        internal static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
    }
}

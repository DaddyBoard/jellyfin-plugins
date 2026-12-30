using System.Diagnostics;

namespace Jellyfin.Plugin.DiscordAuth.Services;

// Only fixed stage names and elapsed milliseconds go into Server-Timing.
internal sealed class SignInTimings
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<string> _stages = [];
    private long _previous;

    internal long Elapsed => _clock.ElapsedMilliseconds;

    internal void Mark(string stage)
    {
        var now = Elapsed;
        _stages.Add(FormattableString.Invariant($"{stage};dur={now - _previous}"));
        _previous = now;
    }

    public override string ToString() => string.Join(", ", _stages) + FormattableString.Invariant($", total;dur={Elapsed}");
}

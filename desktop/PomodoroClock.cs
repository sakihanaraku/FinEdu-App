namespace FinEduApp;

internal enum PomodoroPhase
{
    Focus,
    ShortBreak,
    LongBreak
}

/// <summary>
/// Pure Pomodoro countdown state machine. Callers advance it with elapsed wall time so the
/// countdown does not drift with UI timer jitter. Only the focus length is configurable; short and
/// long breaks plus the long-break cadence come from PomodoroCycle.ForFocus. The clock always starts
/// idle in Focus and never jumps phases on demand: reaching zero automatically moves to the next
/// phase and keeps running (focus -> short break, every Nth focus -> long break, break -> focus),
/// carrying leftover elapsed time into the next phase so long absences stay accurate.
/// </summary>
internal sealed class PomodoroClock
{
    private int focusMinutes;
    private PomodoroCycle cycle;

    internal PomodoroClock(PomodoroSettings settings)
    {
        focusMinutes = PomodoroSettings.ClampFocus(settings.FocusMinutes);
        cycle = PomodoroCycle.ForFocus(focusMinutes);
        Duration = ForPhase(Phase);
        Remaining = Duration;
    }

    internal PomodoroPhase Phase { get; private set; } = PomodoroPhase.Focus;
    internal PomodoroCycle Cycle => cycle;
    internal int FocusMinutes => focusMinutes;
    internal TimeSpan Duration { get; private set; }
    internal TimeSpan Remaining { get; private set; }
    internal bool IsRunning { get; private set; }
    internal int CompletedFocusCount { get; private set; }

    internal TimeSpan ForPhase(PomodoroPhase phase) => TimeSpan.FromMinutes(phase switch
    {
        PomodoroPhase.Focus => focusMinutes,
        PomodoroPhase.ShortBreak => cycle.ShortBreakMinutes,
        PomodoroPhase.LongBreak => cycle.LongBreakMinutes,
        _ => throw new ArgumentOutOfRangeException(nameof(phase))
    });

    internal int MinutesFor(PomodoroPhase phase) => (int)ForPhase(phase).TotalMinutes;

    internal double Progress => Duration.TotalSeconds <= 0
        ? 0
        : Math.Clamp(1d - Remaining.TotalSeconds / Duration.TotalSeconds, 0d, 1d);

    internal static string Format(TimeSpan value)
    {
        var totalSeconds = Math.Max(0, (int)Math.Ceiling(value.TotalSeconds));
        return $"{totalSeconds / 60:00}:{totalSeconds % 60:00}";
    }

    internal void Start()
    {
        if (Remaining <= TimeSpan.Zero) Remaining = Duration;
        IsRunning = true;
    }

    internal void Pause() => IsRunning = false;

    /// <summary>Stops the timer and returns to a fresh Focus phase; the completed focus count is kept.</summary>
    internal void Reset()
    {
        IsRunning = false;
        Phase = PomodoroPhase.Focus;
        Duration = ForPhase(PomodoroPhase.Focus);
        Remaining = Duration;
    }

    /// <summary>
    /// Changes the focus length and the break structure recommended for it. Only allowed while not
    /// running; the current phase timer is reset to the new duration and stays paused.
    /// </summary>
    internal bool SetFocusMinutes(int minutes)
    {
        if (IsRunning) return false;
        focusMinutes = PomodoroSettings.ClampFocus(minutes);
        cycle = PomodoroCycle.ForFocus(focusMinutes);
        Duration = ForPhase(Phase);
        Remaining = Duration;
        return true;
    }

    /// <summary>
    /// Advances a running timer without stopping at phase boundaries. Returns the phases completed
    /// during this step (null if nothing completed) so the UI can remind once with the final phase.
    /// </summary>
    internal List<PomodoroPhase>? Advance(TimeSpan elapsed)
    {
        if (!IsRunning || elapsed <= TimeSpan.Zero) return null;
        Remaining -= elapsed;
        List<PomodoroPhase>? completed = null;

        // Carry overrun into following phases automatically; bound loop for absurdly large inputs.
        for (var guard = 0; Remaining <= TimeSpan.Zero && guard < 10000; guard++)
        {
            var overrun = -Remaining;
            var finished = Phase;
            if (finished == PomodoroPhase.Focus)
            {
                CompletedFocusCount++;
                EnterPhase(CompletedFocusCount % cycle.FocusesPerLongBreak == 0
                    ? PomodoroPhase.LongBreak
                    : PomodoroPhase.ShortBreak);
            }
            else
            {
                EnterPhase(PomodoroPhase.Focus);
            }
            Remaining -= overrun;
            (completed ??= new List<PomodoroPhase>()).Add(finished);
        }
        return completed;
    }

    private void EnterPhase(PomodoroPhase phase)
    {
        Phase = phase;
        Duration = ForPhase(phase);
        Remaining = Duration;
        IsRunning = true;
    }
}

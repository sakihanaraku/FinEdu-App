namespace FinEduApp;

internal enum PomodoroPhase
{
    Focus,
    ShortBreak,
    LongBreak
}

/// <summary>
/// Pure Pomodoro countdown state machine. Callers advance it with elapsed wall time so the
/// countdown does not drift with UI timer jitter. Reaching zero automatically moves to the next
/// phase and keeps running (focus -> short break, every fourth focus -> long break, break -> focus),
/// carrying leftover elapsed time into the next phase so long absences stay accurate.
/// </summary>
internal sealed class PomodoroClock
{
    internal const int FocusesPerLongBreak = 4;

    private int focusMinutes;
    private int shortBreakMinutes;
    private int longBreakMinutes;

    internal PomodoroClock(PomodoroSettings settings)
    {
        focusMinutes = PomodoroSettings.ClampFocus(settings.FocusMinutes);
        shortBreakMinutes = PomodoroSettings.ClampShortBreak(settings.ShortBreakMinutes);
        longBreakMinutes = PomodoroSettings.ClampLongBreak(settings.LongBreakMinutes);
        Duration = ForPhase(Phase);
        Remaining = Duration;
    }

    internal PomodoroPhase Phase { get; private set; } = PomodoroPhase.Focus;
    internal TimeSpan Duration { get; private set; }
    internal TimeSpan Remaining { get; private set; }
    internal bool IsRunning { get; private set; }
    internal int CompletedFocusCount { get; private set; }

    internal TimeSpan ForPhase(PomodoroPhase phase) => TimeSpan.FromMinutes(phase switch
    {
        PomodoroPhase.Focus => focusMinutes,
        PomodoroPhase.ShortBreak => shortBreakMinutes,
        PomodoroPhase.LongBreak => longBreakMinutes,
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

    internal void Reset()
    {
        IsRunning = false;
        Remaining = Duration;
    }

    internal void SwitchPhase(PomodoroPhase phase)
    {
        Phase = phase;
        IsRunning = false;
        Duration = ForPhase(phase);
        Remaining = Duration;
    }

    /// <summary>Changes the configured duration for a phase; changing the active phase resets its timer.</summary>
    internal void SetMinutes(PomodoroPhase phase, int minutes)
    {
        switch (phase)
        {
            case PomodoroPhase.Focus:
                focusMinutes = PomodoroSettings.ClampFocus(minutes);
                break;
            case PomodoroPhase.ShortBreak:
                shortBreakMinutes = PomodoroSettings.ClampShortBreak(minutes);
                break;
            case PomodoroPhase.LongBreak:
                longBreakMinutes = PomodoroSettings.ClampLongBreak(minutes);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(phase));
        }
        if (Phase != phase) return;
        IsRunning = false;
        Duration = ForPhase(phase);
        Remaining = Duration;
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
                EnterPhase(CompletedFocusCount % FocusesPerLongBreak == 0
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

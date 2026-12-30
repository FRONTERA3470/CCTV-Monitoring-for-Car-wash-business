using CarWashMonitor.Models;

namespace CarWashMonitor.Services;

public sealed class ScheduleService
{
    public ScheduleStatusDto Evaluate(ScheduleConfig cfg, DateTime? nowOverride = null)
    {
        var now = nowOverride ?? DateTime.Now;
        var start = TimeOnly.TryParse(cfg.StartTime, out var s) ? s : new TimeOnly(8, 0);
        var end = TimeOnly.TryParse(cfg.EndTime, out var e) ? e : new TimeOnly(22, 0);
        var currentTime = TimeOnly.FromDateTime(now);
        var dayName = now.DayOfWeek.ToString();

        var dayAllowed = cfg.ActiveDays.Any(d => string.Equals(d, dayName, StringComparison.OrdinalIgnoreCase));
        bool timeAllowed;
        if (start == end)
            timeAllowed = true; // Identical start & end means 24-hour active window
        else if (start < end)
            timeAllowed = currentTime >= start && currentTime < end;
        else
            timeAllowed = currentTime >= start || currentTime < end; // Supports overnight schedules too

        var withinSchedule = !cfg.Enabled || (dayAllowed && timeAllowed);
        var isCapturing = withinSchedule || cfg.ManualOverride;

        string reason;
        if (!cfg.Enabled)
            reason = "Schedule disabled — capturing 24/7";
        else if (cfg.ManualOverride && !withinSchedule)
            reason = "Manual Override ON (outside scheduled hours)";
        else if (!dayAllowed)
            reason = $"Paused — {dayName} is not an active day";
        else if (start == end)
            reason = "Active window (24h)";
        else if (withinSchedule)
            reason = $"Active window ({start:HH\\:mm}–{end:HH\\:mm})";
        else
            reason = $"Standby — outside {start:HH\\:mm}–{end:HH\\:mm}";

        var nextTransition = BuildNextTransition(cfg, now, start, end, withinSchedule);

        return new ScheduleStatusDto
        {
            IsCapturing = isCapturing,
            WithinSchedule = withinSchedule,
            ManualOverride = cfg.ManualOverride,
            ScheduleEnabled = cfg.Enabled,
            StartTime = start.ToString("HH:mm"),
            EndTime = end.ToString("HH:mm"),
            CurrentLocalTime = now.ToString("yyyy-MM-dd HH:mm:ss"),
            Reason = reason,
            NextTransitionText = nextTransition,
            ActiveDays = cfg.ActiveDays.ToList()
        };
    }

    private static string BuildNextTransition(
        ScheduleConfig cfg, DateTime now, TimeOnly start, TimeOnly end, bool withinSchedule)
    {
        if (!cfg.Enabled) return "Always active";
        if (start == end && withinSchedule) return "24-hour active window";
        if (withinSchedule)
        {
            var stopDt = now.Date.Add(end.ToTimeSpan());
            if (stopDt <= now) stopDt = stopDt.AddDays(1);
            var span = stopDt - now;
            return $"Stops at {end:HH\\:mm} ({FormatSpan(span)})";
        }

        // Find next allowed day/start time
        for (int offset = 0; offset <= 7; offset++)
        {
            var candidateDate = now.Date.AddDays(offset);
            var candidateDay = candidateDate.DayOfWeek.ToString();
            if (!cfg.ActiveDays.Any(d => string.Equals(d, candidateDay, StringComparison.OrdinalIgnoreCase)))
                continue;
            var candidateStart = candidateDate.Add(start.ToTimeSpan());
            if (candidateStart > now)
            {
                var span = candidateStart - now;
                var dayLabel = offset == 0 ? "today" : offset == 1 ? "tomorrow" : candidateDay;
                return $"Starts {dayLabel} at {start:HH\\:mm} ({FormatSpan(span)})";
            }
        }
        return "No active days selected";
    }

    public static string FormatSpan(TimeSpan span)
    {
        if (span.TotalHours >= 1)
            return $"{(int)span.TotalHours}h {span.Minutes}m";
        if (span.TotalMinutes >= 1)
            return $"{(int)span.TotalMinutes}m {span.Seconds}s";
        return $"{Math.Max(0, span.Seconds)}s";
    }
}

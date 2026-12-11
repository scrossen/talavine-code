using System.Security.Cryptography;
using System.Text;

namespace SwarmCore.Abstractions.Portals;

/// <summary>
/// Deterministic schedule calculator for Portal Watch check-ins.
/// Computes next run timestamps with per-check-in jitter and local quiet-hour avoidance.
/// </summary>
public static class PortalScheduleCalculator
{
    public const int MaxJitterMinutes = 120;

    public static DateTime? ComputeNextRunUtc(
        PortalCheckInDefinition definition,
        DateTime fromUtc,
        TimeZoneInfo? localTimeZone = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (!definition.IsEnabled || definition.DeletedAtUtc is not null)
            return null;

        var baseUtc = fromUtc.Kind == DateTimeKind.Local
            ? fromUtc.ToUniversalTime()
            : DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc);
        TimeSpan interval = definition.Schedule switch
        {
            PortalCheckInSchedule.Daily => TimeSpan.FromDays(1),
            PortalCheckInSchedule.Weekly => TimeSpan.FromDays(7),
            _ => TimeSpan.Zero,
        };
        if (interval == TimeSpan.Zero)
            return null;

        var jitterMinutes = ComputeDeterministicJitterMinutes(definition.Id, baseUtc, definition.JitterMinutes);
        var candidateUtc = baseUtc + interval + TimeSpan.FromMinutes(jitterMinutes);

        var tz = localTimeZone ?? TimeZoneInfo.Local;
        if (definition.QuietHoursStartLocalHour is int qStart and >= 0 and <= 23
            && definition.QuietHoursEndLocalHour is int qEnd and >= 0 and <= 23
            && qStart != qEnd)
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(candidateUtc, tz);
            if (IsInQuietHours(local.Hour, qStart, qEnd))
            {
                var wakeLocalDate = local.Date;
                // Wrap-around window (e.g. 22 -> 07): if currently at/after qStart, wake tomorrow at qEnd:00.
                if (qStart > qEnd && local.Hour >= qStart)
                    wakeLocalDate = wakeLocalDate.AddDays(1);

                var awakeHours = qStart > qEnd ? qStart - qEnd : (24 - qEnd) + qStart;
                var safeWakeJitter = Math.Min(jitterMinutes, Math.Max(0, awakeHours * 60 - 1));
                var wakeLocal = DateTime.SpecifyKind(wakeLocalDate.AddHours(qEnd).AddMinutes(safeWakeJitter), DateTimeKind.Unspecified);
                if (tz.IsInvalidTime(wakeLocal))
                    wakeLocal = wakeLocal.AddHours(1);
                candidateUtc = TimeZoneInfo.ConvertTimeToUtc(wakeLocal, tz);
            }
        }

        return DateTime.SpecifyKind(candidateUtc, DateTimeKind.Utc);
    }

    internal static bool IsInQuietHours(int hour, int startHour, int endHour)
    {
        if (startHour < endHour)
            return hour >= startHour && hour < endHour;
        // Wrap-around across midnight (e.g. 22 .. 7)
        return hour >= startHour || hour < endHour;
    }

    internal static int ComputeDeterministicJitterMinutes(Guid checkInId, DateTime anchorUtc, int maxJitterMinutes)
    {
        var clamped = Math.Clamp(maxJitterMinutes, 0, MaxJitterMinutes);
        if (clamped == 0) return 0;

        var seed = $"{checkInId:N}:{anchorUtc:yyyyMMdd}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        var bucket = BitConverter.ToUInt32(hash, 0);
        return (int)(bucket % (uint)(clamped + 1));
    }
}

namespace FocusTracker.Domain;

// День користувача починається, коли він прокинувся, а не опівночі: гра до 1–3 ночі — це ще вчорашній день.
// Той самий алгоритм, що й у Коуча (supabase/functions/assistant/day.ts і body.ts → estimateSleep):
// пробудження дня D — кінець найдовшої перерви без активності на всіх пристроях (≥ 3 год) у вікні
// з 18:00 D-1 до 18:00 D, якщо вона закінчилась після 04:00 D. Доки пробудження не видно — триває
// попередній день; якщо сну не видно зовсім, новий день починається о 14:00.
public static class UserDay
{
    public const int FallbackHour = 14;
    private const int MinSleepMinutes = 180;
    private const int WindowStartMinute = 18 * 60;
    private const int MinWakeMinute = 4 * 60;

    // bitmap(дата) — об'єднані хвилини активності всіх пристроїв за дату (MinuteBitmap) або null
    public static DateTime Start(DateTime now, Func<DateTime, byte[]?> bitmap)
    {
        var today = now.Date;
        var wake = Wake(today, now, bitmap);
        if (wake != null)
            return wake.Value;
        if (now.Hour >= FallbackHour)
            return today.AddHours(FallbackHour);
        var yesterday = today.AddDays(-1);
        return Wake(yesterday, now, bitmap) ?? yesterday.AddHours(FallbackHour);
    }

    private static DateTime? Wake(DateTime date, DateTime now, Func<DateTime, byte[]?> bitmap)
    {
        var prev = bitmap(date.AddDays(-1));
        var day = bitmap(date);
        if (prev == null && day == null)
            return null;

        bool Active(int m)
        {
            var b = m < 1440 ? prev : day;
            var i = m % 1440;
            return b != null && (b[i >> 3] & (1 << (i & 7))) != 0;
        }

        var to = 1440 + WindowStartMinute;
        var nowMinute = now.Hour * 60 + now.Minute;
        if (now.Date == date) to = Math.Min(to, 1440 + nowMinute);
        else if (now.Date == date.AddDays(-1)) to = Math.Min(to, nowMinute);
        else if (now.Date < date) return null;

        // Найдовша завершена перерва; перерва, що триває досі, — ще сон
        int bestStart = -1, bestEnd = -1, gapStart = -1;
        for (var m = WindowStartMinute; m < to; m++)
        {
            if (!Active(m))
            {
                if (gapStart < 0) gapStart = m;
                continue;
            }
            if (gapStart >= 0 && m - gapStart >= MinSleepMinutes && m - gapStart > bestEnd - bestStart)
            {
                bestStart = gapStart;
                bestEnd = m;
            }
            gapStart = -1;
        }
        if (bestEnd < 1440 + MinWakeMinute)
            return null;
        return date.AddMinutes(bestEnd - 1440);
    }

    // Почасова статистика: година належить дню, в який потрапляє її кінець (ГГ:59) — у годину пробудження
    // використання вже після пробудження, а в годину, коли ліг, — ще до сну
    public static bool HourIsAfter(DateTime date, int hour, DateTime start) =>
        date.Date.AddHours(hour).AddMinutes(59) >= start;
}

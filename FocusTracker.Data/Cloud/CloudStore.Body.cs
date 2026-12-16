using Npgsql;

namespace FocusTracker.Data.Cloud
{
    // Сон і кроки за день для сторінки статистики. Таблиці створює хмарна функція Коуча,
    // тож будь-якої з них може ще не бути: тоді просто немає даних.
    // SleepRange — «03:50–11:20», коли відомо, коли ліг і встав.
    public record CloudBodyDay(DateOnly Date, int? SleepMinutes, int? Steps, string? SleepRange = null);

    public partial class CloudStore
    {
        public async Task<Dictionary<DateOnly, CloudBodyDay>> GetBodyDaysAsync(DateOnly from, DateOnly to, CancellationToken token = default)
        {
            var sleep = new Dictionary<DateOnly, int>();
            var steps = new Dictionary<DateOnly, int>();
            var ranges = new Dictionary<DateOnly, string>();

            await using var connection = await OpenAsync(token);

            // Підсумки днів Коуча: сон і кроки за завершені дні
            await ReadOptionalAsync(connection, """
                select date, sleep_min, steps from public.ft_coach_days where date between @from and @to;
                """, from, to, reader =>
            {
                var date = DateOnly.FromDateTime(reader.GetDateTime(0));
                if (!reader.IsDBNull(1)) sleep[date] = reader.GetInt32(1);
                if (!reader.IsDBNull(2)) steps[date] = reader.GetInt32(2);
            }, token);

            // Сон минулих ночей, який функція Коуча оновлює кожні 5 хв — є одразу після пробудження,
            // а підсумок дня (ft_coach_days) з'являється лише після завершення дня
            await ReadOptionalAsync(connection, """
                select date, minutes, bed, wake from public.ft_sleep_nights where date between @from and @to;
                """, from, to, reader =>
            {
                var date = DateOnly.FromDateTime(reader.GetDateTime(0));
                var minutes = reader.GetInt32(1);
                if (minutes <= 0) return;
                sleep[date] = minutes;
                var bed = reader.GetString(2);
                var wake = reader.GetString(3);
                if (bed.Length > 0 && wake.Length > 0) ranges[date] = $"{bed}–{wake}";
            }, token);

            // Кроки з телефона (Health Connect) — свіжіші, ніж підсумок дня
            await ReadOptionalAsync(connection, """
                select date, max(steps) from public.ft_health_steps where date between @from and @to group by date;
                """, from, to, reader =>
            {
                steps[DateOnly.FromDateTime(reader.GetDateTime(0))] = reader.GetInt32(1);
            }, token);

            // Сон, який користувач назвав сам, важливіший за оцінку
            await ReadOptionalAsync(connection, """
                select date, extract(epoch from (wake_at - bed_at)) / 60 from public.ft_sleep where date between @from and @to;
                """, from, to, reader =>
            {
                var minutes = Convert.ToDouble(reader.GetValue(1));
                if (minutes <= 0) return;
                var date = DateOnly.FromDateTime(reader.GetDateTime(0));
                sleep[date] = (int)Math.Round(minutes);
            }, token);

            var result = new Dictionary<DateOnly, CloudBodyDay>();
            foreach (var date in sleep.Keys.Union(steps.Keys))
            {
                result[date] = new CloudBodyDay(date,
                    sleep.TryGetValue(date, out var s) ? s : null,
                    steps.TryGetValue(date, out var st) ? st : null,
                    ranges.TryGetValue(date, out var r) ? r : null);
            }
            return result;
        }

        private static async Task ReadOptionalAsync(NpgsqlConnection connection, string sql, DateOnly from, DateOnly to,
            Action<NpgsqlDataReader> read, CancellationToken token)
        {
            try
            {
                await using var command = new NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("from", from);
                command.Parameters.AddWithValue("to", to);
                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                    read(reader);
            }
            catch (PostgresException ex) when (ex.SqlState is UndefinedTable or "42703")
            {
                // Таблиці або колонки ще немає
            }
        }
    }
}

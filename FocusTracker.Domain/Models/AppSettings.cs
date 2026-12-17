namespace FocusTracker.Domain.Models;

using FocusTracker.Domain;

public class AppSettings
{
    public const int DefaultIdleThresholdMinutes = 3;
    public const int MinIdleThresholdMinutes = 1;
    public const int MaxIdleThresholdMinutes = 60;

    // Скільки хвилин без введення, звуку чи повноекранного вікна до того, як час перестає рахуватись
    public int IdleThresholdMinutes { get; set; } = DefaultIdleThresholdMinutes;

    // Ідентифікатор цього пристрою в хмарній базі; створюється один раз
    public Guid DeviceId { get; set; }

    // Назва пристрою, яку бачать інші пристрої (за замовчуванням — ім'я комп'ютера)
    public string DeviceName { get; set; } = string.Empty;

    public bool CloudSyncEnabled { get; set; }

    // Рядок підключення до хмарної бази, зашифрований DPAPI для поточного користувача Windows
    public string? CloudConnectionProtected { get; set; }

    // === Джарвіс: асистент продуктивності на базі Claude
    public const string DefaultJarvisModel = "gemini-3.5-flash-lite";
    public const int DefaultJarvisCheckMinutes = 20;

    public bool JarvisEnabled { get; set; }

    public string JarvisModel { get; set; } = DefaultJarvisModel;

    // Цілі та пріоритети своїми словами — Джарвіс оцінює поведінку відносно них
    public string Goals { get; set; } = string.Empty;

    // Додаткові правила: коли нагадувати, що вважати відпочинком тощо
    public string JarvisRules { get; set; } = string.Empty;

    public int JarvisCheckMinutes { get; set; } = DefaultJarvisCheckMinutes;

    // Чи може Джарвіс сам вмикати фокус-режим, що закриває відволікаючі програми
    public bool JarvisMayStartFocus { get; set; } = true;

    // === Спільні для всіх пристроїв налаштування (Коуч і поріг простою) живуть у хмарі, ft_assistant_settings.
    // Змінені тут, але ще не відправлені в хмару — тоді вони перемагають хмарні
    public bool SharedSettingsDirty { get; set; }

    // Час зміни хмарного рядка (за годинником сервера), який уже застосовано на цьому пристрої
    public DateTime? SharedSettingsSyncedAtUtc { get; set; }

    // === Знімки екрана для Коуча (лише цей пристрій, за замовчуванням вимкнено)
    public const int DefaultScreenshotMinutes = 10;

    public bool ScreenshotsEnabled { get; set; }

    public int ScreenshotMinutes { get; set; } = DefaultScreenshotMinutes;

    // Слова через кому чи з нового рядка: програма чи заголовок вікна з ними не знімаються
    public string ScreenshotExcluded { get; set; } = ScreenshotPolicy.DefaultExcluded;

    // === Голос Коучу через мікрофон ПК (лише цей пристрій). Розпізнавання локальне (Whisper), звук не зберігається
    // off — лише кнопка 🎤 у чаті; wake — фрази зі звертанням «Коуч, …» ідуть у чат;
    // all — ще й усе інше почуте йде Коучу як контекст (текст 7 днів у хмарі)
    public string VoiceMode { get; set; } = VoicePhrase.ModeOff;

    // Модель Whisper: turbo (large-v3-turbo, найточніша, ~880 МБ, на відеокарті), small (~190 МБ) або base (~60 МБ);
    // завантажується при першому використанні
    public string VoiceModel { get; set; } = "turbo";

    // Мова розпізнавання: ru, uk або auto (автовизначення гірше на коротких фразах)
    public string VoiceLanguage { get; set; } = "ru";

    // Читати вголос відповіді Коуча на голосові звертання
    public bool VoiceSpeakReplies { get; set; }

    // === Віджет на робочому столі (лише цей пристрій)
    public bool WidgetEnabled { get; set; }

    // Вигляд віджета: compact, focus, coach, day, strip
    public string WidgetStyle { get; set; } = "compact";

    // Поверх інших вікон чи звичайне вікно, яке перекривають інші програми
    public bool WidgetTopmost { get; set; } = true;

    // Під курсором віджет плавно зникає й пропускає кліки до вікон за ним (Ctrl — не зникати)
    public bool WidgetHideOnHover { get; set; } = true;

    // Де користувач залишив віджет; null — правий нижній кут екрана
    public double? WidgetLeft { get; set; }
    public double? WidgetTop { get; set; }

    public AppSettings Clone() => (AppSettings)MemberwiseClone();

    public AppSettings Normalized()
    {
        var copy = Clone();
        copy.IdleThresholdMinutes = Math.Clamp(IdleThresholdMinutes, MinIdleThresholdMinutes, MaxIdleThresholdMinutes);
        copy.JarvisCheckMinutes = Math.Clamp(JarvisCheckMinutes, 5, 120);
        copy.ScreenshotMinutes = Math.Clamp(ScreenshotMinutes, 3, 120);
        copy.ScreenshotExcluded ??= string.Empty;
        copy.VoiceMode = VoicePhrase.NormalizeMode(VoiceMode);
        copy.VoiceModel = VoiceModel is "base" or "small" ? VoiceModel : "turbo";
        copy.VoiceLanguage = VoiceLanguage is "uk" or "auto" ? VoiceLanguage : "ru";
        if (string.IsNullOrWhiteSpace(copy.JarvisModel))
            copy.JarvisModel = DefaultJarvisModel;
        if (copy.DeviceId == Guid.Empty)
            copy.DeviceId = Guid.NewGuid();
        if (string.IsNullOrWhiteSpace(copy.DeviceName))
            copy.DeviceName = Environment.MachineName;
        copy.DeviceName = copy.DeviceName.Trim();
        return copy;
    }
}

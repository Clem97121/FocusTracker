using Android.App;
using Android.Content;
using Android.Speech;

namespace FocusTracker.Mobile.Platforms.Android;

// Голосове повідомлення Коучу: системне розпізнавання мовлення (Google) перетворює голос на текст.
// Мікрофон слухає лише після натискання кнопки і лише поки відкрито вікно розпізнавання;
// аудіо застосунок не отримує й не зберігає — тільки готовий текст
public static class VoiceInput
{
    private const int RequestCode = 4711;
    private static TaskCompletionSource<string?>? _pending;

    public static bool IsAvailable(Activity activity) =>
        new Intent(RecognizerIntent.ActionRecognizeSpeech).ResolveActivity(activity.PackageManager!) != null
        || SpeechRecognizer.IsRecognitionAvailable(activity);

    // Повертає розпізнаний текст або null, якщо користувач скасував чи нічого не почуто
    public static Task<string?> ListenAsync(Activity activity, string language = "ru-RU")
    {
        _pending?.TrySetResult(null);
        _pending = new TaskCompletionSource<string?>();

        var intent = new Intent(RecognizerIntent.ActionRecognizeSpeech);
        intent.PutExtra(RecognizerIntent.ExtraLanguageModel, RecognizerIntent.LanguageModelFreeForm);
        intent.PutExtra(RecognizerIntent.ExtraLanguage, language);
        intent.PutExtra(RecognizerIntent.ExtraLanguagePreference, language);
        intent.PutExtra(RecognizerIntent.ExtraPrompt, "Говоріть, Коуч слухає…");
        intent.PutExtra(RecognizerIntent.ExtraMaxResults, 1);
        // Довші паузи, щоб можна було подумати посеред речення
        intent.PutExtra(RecognizerIntent.ExtraSpeechInputCompleteSilenceLengthMillis, 3000L);
        intent.PutExtra(RecognizerIntent.ExtraSpeechInputPossiblyCompleteSilenceLengthMillis, 3000L);
        activity.StartActivityForResult(intent, RequestCode);
        return _pending.Task;
    }

    // Викликає MainActivity.OnActivityResult
    public static void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        if (requestCode != RequestCode || _pending == null) return;
        var text = resultCode == Result.Ok
            ? data?.GetStringArrayListExtra(RecognizerIntent.ExtraResults)?.FirstOrDefault()
            : null;
        _pending.TrySetResult(string.IsNullOrWhiteSpace(text) ? null : text);
        _pending = null;
    }
}

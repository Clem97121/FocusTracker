using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using FocusTracker.Mobile.Platforms.Android;

namespace FocusTracker.Mobile;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
// Health Connect показує цей екран за посиланням «чому програмі потрібні дані»; без нього дозволи не видаються
[IntentFilter(["android.intent.action.VIEW_PERMISSION_USAGE"], Categories = ["android.intent.category.HEALTH_PERMISSIONS"])]
public class MainActivity : MauiAppCompatActivity
{
	// Застосунок відкрили зі сповіщення Коуча — головна сторінка відкриє чат
	public static bool OpenChatRequested { get; set; }

	public static event Action? OpenChat;

	// Користувач відповів на системний запит дозволів (напр. Health Connect) — головна оновлює стан
	public static event Action? PermissionsChanged;

	public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
	{
		base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
		PermissionsChanged?.Invoke();
	}

	protected override void OnCreate(Bundle? savedInstanceState)
	{
		base.OnCreate(savedInstanceState);
		HandleIntent(Intent);
	}

	protected override void OnNewIntent(Intent? intent)
	{
		base.OnNewIntent(intent);
		HandleIntent(intent);
	}

	protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
	{
		base.OnActivityResult(requestCode, resultCode, data);
		VoiceInput.OnActivityResult(requestCode, resultCode, data);
	}

	private static void HandleIntent(Intent? intent)
	{
		if (intent?.GetBooleanExtra(CoachNotifications.OpenChatExtra, false) != true) return;
		OpenChatRequested = true;
		OpenChat?.Invoke();
	}
}

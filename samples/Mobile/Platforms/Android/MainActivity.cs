using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Samples.Mobile.Services.NativeCalling;
using OpenConnect.Samples.Mobile.Services.Notifications;

namespace OpenConnect.Samples.Mobile;

[Activity(
    Theme = "@style/Maui.SplashTheme",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.ScreenSize
        | ConfigChanges.Orientation
        | ConfigChanges.UiMode
        | ConfigChanges.ScreenLayout
        | ConfigChanges.SmallestScreenSize
        | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        EnsureNotificationChannels();
        DispatchWakeupIntent(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        DispatchWakeupIntent(intent);
    }

    protected override void OnStop()
    {
        base.OnStop();
        // Release microphone and native audio hardware cleanly when app enters background.
        var calling = IPlatformApplication.Current?.Services.GetService<IMobileCallingService>();
        if (calling is { IsCallActive: true })
        {
            _ = calling.HandleAppBackgroundedAsync();
        }
    }

    private static void DispatchWakeupIntent(Intent? intent)
    {
        if (intent is null)
        {
            return;
        }

        var conversationId = intent.GetStringExtra("conversation_id")
            ?? intent.GetStringExtra("oc_conversation_id");

        if (string.IsNullOrWhiteSpace(conversationId))
        {
            return;
        }

        var notifications = IPlatformApplication.Current?.Services.GetService<IMobileNotificationService>();
        notifications?.HandleIncomingWakeupIntent(conversationId);
    }

    private void EnsureNotificationChannels()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            return;
        }

        var manager = GetSystemService(NotificationService) as NotificationManager;
        if (manager is null)
        {
            return;
        }

        var messagesChannel = new NotificationChannel(
            "oc_imsg_messages",
            "OpenConnect Messages",
            NotificationImportance.High)
        {
            Description = "Opaque wake-up alerts for encrypted OpenConnect messages."
        };
        var callsChannel = new NotificationChannel(
            "oc_imsg_calls",
            "OpenConnect Incoming Calls",
            NotificationImportance.High)
        {
            Description = "Incoming voice call invitations requiring explicit user consent."
        };

        manager.CreateNotificationChannel(messagesChannel);
        manager.CreateNotificationChannel(callsChannel);
    }
}

using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Winky;

internal static class SpeechFeedback
{
    private static dynamic? voice;

    internal static void Attach(Window window, Func<bool> enabled)
    {
        window.GotKeyboardFocus += (_, e) =>
        {
            if (!enabled() || e.NewFocus is not FrameworkElement item) return;
            string name = AutomationProperties.GetName(item);
            if (string.IsNullOrWhiteSpace(name))
                name = (item as ContentControl)?.Content as string ?? item.ToolTip as string ?? "";
            if (name.Length > 0) Say(name);
        };
        window.IsVisibleChanged += (_, _) => { if (!window.IsVisible) Stop(); };
    }

    internal static void Stop() { if (voice != null) Say(""); }

    internal static void Say(string text)
    {
        try
        {
            voice ??= Activator.CreateInstance(Type.GetTypeFromProgID("SAPI.SpVoice", true)!);
            voice!.Speak(text, 19); // asynchronous, purge pending speech, plain text
        }
        catch (Exception) { voice = null; } // Speech components can be absent on Windows N.
    }
}

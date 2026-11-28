using Android.Views;
using System.Runtime.Versioning;

namespace VaultMedia.AndroidClient;

[SupportedOSPlatform("android30.0")]
internal sealed class MediaInsets : Java.Lang.Object, View.IOnApplyWindowInsetsListener
{
    public WindowInsets OnApplyWindowInsets(View? view, WindowInsets? insets)
    {
        ArgumentNullException.ThrowIfNull(insets);
        var safe = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout() | WindowInsets.Type.Ime());
        view?.SetPadding(safe.Left, safe.Top, safe.Right, safe.Bottom);
        return insets;
    }
}

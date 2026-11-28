using Android.Views;
using System.Runtime.Versioning;

namespace VaultMedia.AndroidClient;

[SupportedOSPlatform("android30.0")]
internal sealed class MediaInsets(Action<WindowInsets> apply) : Java.Lang.Object, View.IOnApplyWindowInsetsListener
{
    public WindowInsets OnApplyWindowInsets(View? view, WindowInsets? insets)
    {
        ArgumentNullException.ThrowIfNull(insets);
        apply(insets);
        return insets;
    }
}

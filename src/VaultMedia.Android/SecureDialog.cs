using Android.App;
using Android.Views;

namespace VaultMedia.AndroidClient;

internal static class SecureDialog
{
    // Dialogs have their own window. Secure it before the first frame is shown.
    internal static AlertDialog CreateSecure(this AlertDialog.Builder builder)
    {
        var dialog = builder.Create()!;
        dialog.Window!.AddFlags(WindowManagerFlags.Secure);
        return dialog;
    }

    internal static AlertDialog ShowSecure(this AlertDialog.Builder builder)
    {
        var dialog = builder.CreateSecure();
        dialog.Show();
        return dialog;
    }
}

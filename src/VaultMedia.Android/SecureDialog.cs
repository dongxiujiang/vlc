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
        var decor = dialog.Window.DecorView;
        decor.ViewTreeObserver!.WindowFocusChange += (_, e) =>
        {
            if (decor.FindViewById(Android.Resource.Id.Content) is { } content)
                content.Visibility = e.HasFocus ? ViewStates.Visible : ViewStates.Invisible;
        };
        var context = builder.Context;
        while (context is Android.Content.ContextWrapper wrapper && context is not MainActivity) context = wrapper.BaseContext;
        if (context is MainActivity owner) owner.TrackDialog(dialog);
        return dialog;
    }

    internal static AlertDialog ShowSecure(this AlertDialog.Builder builder)
    {
        var dialog = builder.CreateSecure();
        dialog.Show();
        return dialog;
    }
}

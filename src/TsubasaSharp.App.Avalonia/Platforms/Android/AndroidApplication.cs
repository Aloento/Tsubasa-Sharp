using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

[Application]
public class AndroidApplication : AvaloniaAndroidApplication<App>
{
    protected AndroidApplication(nint javaReference, JniHandleOwnership transfer) : base(javaReference, transfer)
    {
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder) =>
        base.CustomizeAppBuilder(builder).WithInterFont();
}

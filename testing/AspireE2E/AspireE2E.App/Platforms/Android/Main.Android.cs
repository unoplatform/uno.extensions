using Android.Runtime;
using Uno.UI.Hosting;

namespace AspireE2E.App.Droid;

[global::Android.App.Application(
	Label = "AspireE2E",
	LargeHeap = true,
	HardwareAccelerated = true,
	Theme = "@style/AppTheme")]
public class Application : Uno.UI.Runtime.Android.NativeApplication
{
	public Application(IntPtr javaReference, JniHandleOwnership transfer)
		: base(javaReference, transfer)
	{
	}

	protected override UnoPlatformHost CreateHost() =>
		UnoPlatformHostBuilder.Create()
			.App(() => new App())
			.UseAndroid()
			.Build();
}

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Uno.Extensions.Navigation.UI.Tests.ViewModels;
using Uno.Extensions;

namespace Uno.Extensions.Navigation.UI.Tests.Pages;

public sealed partial class HotReloadVmPage : Page, IInjectable<INavigator>
{
	private readonly TextBlock _text;

	public HotReloadVmPage()
	{
		_text = new TextBlock();
		Content = _text;
		DataContextChanged += OnDataContextChanged;
	}

	public string? DisplayedValue => (DataContext as HotReloadVm)?.DisplayedValue;

	/// <summary>The navigator the last data-context refresh injected into this page.</summary>
	public INavigator? InjectedNavigator { get; private set; }

	/// <inheritdoc />
	public void Inject(INavigator entity) => InjectedNavigator = entity;

	private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
	{
		_text.Text = (args.NewValue as HotReloadVm)?.DisplayedValue;
	}
}

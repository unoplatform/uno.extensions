using Microsoft.UI.Xaml.Controls;
using Uno.Extensions.Navigation.UI;

namespace Uno.Extensions.Navigation.UI.Tests.Pages;

/// <summary>
/// Host page with two sibling frame regions, both live at once (unlike a Visibility panel, which
/// keeps only the shown child in the region tree). Layout:
///   OuterGrid (Region.Attached)
///     ├── FrameOne (Region.Attached, Region.Name="RegionOne")
///     └── FrameTwo (Region.Attached, Region.Name="RegionTwo")
/// </summary>
public sealed partial class RehookTwoFramesPage : Page
{
	/// <summary>Region name, and route name, of <see cref="FrameOne"/>.</summary>
	public const string RegionOneName = "RegionOne";

	/// <summary>Region name, and route name, of <see cref="FrameTwo"/>.</summary>
	public const string RegionTwoName = "RegionTwo";

	public Frame FrameOne { get; }

	public Frame FrameTwo { get; }

	public RehookTwoFramesPage()
	{
		var outerGrid = new Grid();
		Region.SetAttached(outerGrid, true);
		outerGrid.ColumnDefinitions.Add(new ColumnDefinition());
		outerGrid.ColumnDefinitions.Add(new ColumnDefinition());

		FrameOne = CreateRegionFrame(RegionOneName);
		outerGrid.Children.Add(FrameOne);

		FrameTwo = CreateRegionFrame(RegionTwoName);
		Grid.SetColumn(FrameTwo, 1);
		outerGrid.Children.Add(FrameTwo);

		Content = outerGrid;
	}

	private static Frame CreateRegionFrame(string regionName)
	{
		var frame = new Frame();
		Region.SetAttached(frame, true);
		Region.SetName(frame, regionName);
		return frame;
	}
}

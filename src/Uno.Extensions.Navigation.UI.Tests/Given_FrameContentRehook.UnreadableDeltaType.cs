#if !__ANDROID__ && !__IOS__ && !__WASM__ && !WINDOWS && !__MACCATALYST__
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Navigation.UI.Tests.Pages;
using Uno.Extensions.Navigation.UI.Tests.ViewModels;
using Uno.UI.RuntimeTests;

namespace Uno.Extensions.Navigation.UI.Tests;

/// <summary>
/// uno.extensions#3352: a hot-reload delta can hold a generated type whose
/// <see cref="MetadataUpdateOriginalTypeAttribute"/> names a type the runtime cannot load.
/// The re-hook must skip that type instead of throwing out of the hot-reload walk.
/// See specs/030-frame-rehook-unreadable-delta-type/spec.md.
/// </summary>
public partial class Given_FrameContentRehook
{
	[TestMethod]
	public async Task When_DeltaHasUnreadableTypeAndViewModel_Then_ViewModelIsRebuilt()
	{
		var unreadable = CreateTypeWithUnloadableOriginalType();
		var (host, frame, frameNavigator) = await SetupNavigationAsync();

		try
		{
			var originalVm = ((HotReloadVmPage)frame.Content).DataContext.Should().BeOfType<HotReloadVm>().Subject;
			var replacement = SwapFrameContent(frame, originalVm);

			// Listed before the view model, so every delta type after it must still be checked.
			frameNavigator.RehookCurrentViewAfterHotReload(new[] { unreadable, typeof(HotReloadVmPage), typeof(HotReloadVm) });

			using var cts = new CancellationTokenSource(Timeout);
			await UIHelper.WaitFor(
				() => replacement.DataContext is HotReloadVm vm && !ReferenceEquals(vm, originalVm),
				cts.Token);

			Uno.Extensions.Navigation.UI.Region.GetName(replacement).Should().Be("HotReloadVmPage",
				"the replacement must be re-hooked as the region's view");
		}
		finally
		{
			await host.StopAsync();
		}
	}

	[TestMethod]
	public async Task When_XamlOnlyDeltaHasUnreadableType_Then_CopiedViewModelIsPreserved()
	{
		var unreadable = CreateTypeWithUnloadableOriginalType();
		var (host, frame, frameNavigator) = await SetupNavigationAsync();

		try
		{
			var originalVm = ((HotReloadVmPage)frame.Content).DataContext.Should().BeOfType<HotReloadVm>().Subject;
			var replacement = SwapFrameContent(frame, originalVm);

			frameNavigator.RehookCurrentViewAfterHotReload(new[] { unreadable, typeof(HotReloadVmPage) });

			// The refresh is deferred onto the dispatcher; give it time to run.
			await Task.Delay(500);

			replacement.DataContext.Should().BeSameAs(originalVm,
				"a type whose original type cannot be read is not the mapped view model, so the copied DataContext stays");
		}
		finally
		{
			await host.StopAsync();
		}
	}

	/// <summary>
	/// Emits a type carrying a <see cref="MetadataUpdateOriginalTypeAttribute"/> whose argument names a
	/// type missing from an assembly that loads, the shape that makes reading its attributes throw.
	/// </summary>
	private static Type CreateTypeWithUnloadableOriginalType()
	{
		var assemblyName = "UnreadableDeltaType_" + Guid.NewGuid().ToString("N");
		var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(assemblyName), AssemblyBuilderAccess.Run);
		var builder = assembly.DefineDynamicModule(assemblyName).DefineType("Updated#2", TypeAttributes.Public | TypeAttributes.Class);

		var constructor = typeof(MetadataUpdateOriginalTypeAttribute).GetConstructor(new[] { typeof(Type) })!;
		var missingType = $"MissingPage+MissingTemplate, {typeof(Given_FrameContentRehook).Assembly.FullName}";
		builder.SetCustomAttribute(constructor, SingleTypeArgumentBlob(missingType));

		var type = builder.CreateType()!;
		FluentActions.Invoking(() => type.GetCustomAttributes(inherit: false))
			.Should().Throw<TypeLoadException>("the test needs a type whose attributes cannot be read");

		return type;
	}

	// ECMA-335 II.23.3 custom attribute blob: prolog, one SerString argument, no named arguments.
	private static byte[] SingleTypeArgumentBlob(string typeName)
	{
		var name = Encoding.UTF8.GetBytes(typeName);
		var blob = new List<byte> { 0x01, 0x00 };
		if (name.Length < 0x80)
		{
			blob.Add((byte)name.Length);
		}
		else
		{
			blob.Add((byte)(0x80 | (name.Length >> 8)));
			blob.Add((byte)(name.Length & 0xFF));
		}

		blob.AddRange(name);
		blob.Add(0x00);
		blob.Add(0x00);
		return blob.ToArray();
	}
}
#endif

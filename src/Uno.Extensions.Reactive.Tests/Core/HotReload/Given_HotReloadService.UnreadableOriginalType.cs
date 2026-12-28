using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Reactive.Bindings;
using Uno.Extensions.Reactive.Core.HotReload;

namespace Uno.Extensions.Reactive.Tests.Core.HotReload;

/// <summary>
/// uno.extensions#3361: a hot-reload delta can hold a generated type whose
/// <see cref="MetadataUpdateOriginalTypeAttribute"/> names a type that cannot be loaded, so reading
/// its attributes throws. See specs/031-mvux-hr-unreadable-original-type/spec.md.
/// </summary>
public partial class Given_HotReloadService
{
	[TestMethod]
	public void When_OriginalTypeCannotBeLoaded_Then_GetOriginalTypeReturnsNull()
	{
		var unreadable = CreateTypeWithUnloadableOriginalType(asModel: false);

		var original = HotReloadService.GetOriginalType(unreadable);

		original.Should().BeNull("a type whose original type cannot be read has no original type");
	}

	[TestMethod]
	public void When_UnreadableModelTypePrecedesModelUpdate_Then_ModelUpdateIsTracked()
	{
		var unreadableModel = CreateTypeWithUnloadableOriginalType(asModel: true);
		var modelGeneration = CreateModelGeneration(originalModel: typeof(OriginalModelStub));

		HotReloadService.UpdateApplication(new[] { unreadableModel, modelGeneration });

		HotReloadService.TrackedShadowCount.Should().Be(1,
			"the new generation of the other model must still be recorded after the unreadable type");
	}

	/// <summary>
	/// Emits a model type linked to <paramref name="originalModel"/> by
	/// <see cref="MetadataUpdateOriginalTypeAttribute"/>, the shape of a model hot reload recreated.
	/// </summary>
	private static Type CreateModelGeneration(Type originalModel)
	{
		var builder = DefineEmittedType();
		builder.SetCustomAttribute(ModelAttributeBuilder());
		var constructor = typeof(MetadataUpdateOriginalTypeAttribute).GetConstructor(new[] { typeof(Type) })!;
		builder.SetCustomAttribute(new CustomAttributeBuilder(constructor, new object[] { originalModel }));
		return builder.CreateType()!;
	}

	/// <summary>
	/// Emits a type carrying a <see cref="MetadataUpdateOriginalTypeAttribute"/> whose argument names a
	/// type missing from an assembly that loads, the shape that makes reading its attributes throw.
	/// </summary>
	private static Type CreateTypeWithUnloadableOriginalType(bool asModel)
	{
		var builder = DefineEmittedType();
		if (asModel)
		{
			builder.SetCustomAttribute(ModelAttributeBuilder());
		}

		var constructor = typeof(MetadataUpdateOriginalTypeAttribute).GetConstructor(new[] { typeof(Type) })!;
		var missingType = $"MissingPage+MissingTemplate, {typeof(Given_HotReloadService).Assembly.GetName().Name}";
		builder.SetCustomAttribute(constructor, SingleTypeArgumentBlob(missingType));

		var type = builder.CreateType()!;
		FluentActions.Invoking(() => type.GetCustomAttributes(inherit: false))
			.Should().Throw<TypeLoadException>("the test needs a type whose attributes cannot be read");
		if (asModel)
		{
			type.GetCustomAttribute<ModelAttribute>().Should().NotBeNull(
				"the type must pass the model check, so the hot-reload pass reaches its original type");
		}

		return type;
	}

	private static CustomAttributeBuilder ModelAttributeBuilder()
		=> new(typeof(ModelAttribute).GetConstructor(new[] { typeof(Type) })!, new object[] { typeof(BindableStub) });

	private static TypeBuilder DefineEmittedType()
	{
		var assemblyName = "HotReloadDeltaType_" + Guid.NewGuid().ToString("N");
		var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(assemblyName), AssemblyBuilderAccess.Run);
		return assembly.DefineDynamicModule(assemblyName).DefineType("Updated#2", TypeAttributes.Public | TypeAttributes.Class);
	}

	// ECMA-335 II.23.3 custom attribute blob: prolog, one SerString argument, no named arguments.
	private static byte[] SingleTypeArgumentBlob(string typeName)
	{
		var name = Encoding.UTF8.GetBytes(typeName);
		name.Length.Should().BeLessThan(0x80, "the blob writes the string length as a single byte");

		var blob = new List<byte> { 0x01, 0x00, (byte)name.Length };
		blob.AddRange(name);
		blob.Add(0x00);
		blob.Add(0x00);
		return blob.ToArray();
	}

	private sealed class OriginalModelStub { }

	private sealed class BindableStub { }
}

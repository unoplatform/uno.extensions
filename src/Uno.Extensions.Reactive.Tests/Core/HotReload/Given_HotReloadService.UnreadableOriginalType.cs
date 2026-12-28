using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Reactive.Bindings;
using Uno.Extensions.Reactive.Core.HotReload;

namespace Uno.Extensions.Reactive.Tests.Core.HotReload;

// see specs/031-mvux-hr-unreadable-original-type/spec.md
public partial class Given_HotReloadService
{
	private const string MissingTypeInMissingAssembly = "MissingPage, Does.Not.Exist";

	private static readonly ConstructorInfo _originalTypeAttributeConstructor
		= typeof(MetadataUpdateOriginalTypeAttribute).GetConstructor(new[] { typeof(Type) })!;

	private static readonly string _missingTypeInLoadedAssembly
		= $"MissingPage+MissingTemplate, {typeof(Given_HotReloadService).Assembly.GetName().Name}";

	[TestMethod]
	public void When_OriginalTypeCannotBeLoaded_Then_GetOriginalTypeReturnsNull()
	{
		var unreadable = CreateTypeWithOriginalTypeNamed(_missingTypeInLoadedAssembly);
		AssertAttributesCannotBeRead<TypeLoadException>(unreadable);

		var original = HotReloadService.GetOriginalType(unreadable);
		var originalOnSecondCall = HotReloadService.GetOriginalType(unreadable);

		original.Should().BeNull("a type whose original type cannot be loaded has no original type");
		originalOnSecondCall.Should().BeNull("a type that failed keeps having no original type");
	}

	[TestMethod]
	public void When_OriginalTypeAssemblyCannotBeLoaded_Then_GetOriginalTypeReturnsNull()
	{
		var unreadable = CreateTypeWithOriginalTypeNamed(MissingTypeInMissingAssembly);
		AssertAttributesCannotBeRead<FileNotFoundException>(unreadable);

		var original = HotReloadService.GetOriginalType(unreadable);

		original.Should().BeNull("a type whose original type's assembly cannot be loaded has no original type");
	}

	[TestMethod]
	public void When_AnotherAttributeCannotBeLoaded_Then_ModelUpdateIsTracked()
	{
		var builder = DefineEmittedType();
		builder.SetCustomAttribute(typeof(TypeTagAttribute).GetConstructor(new[] { typeof(Type) })!, SingleTypeArgumentBlob(_missingTypeInLoadedAssembly));
		builder.SetCustomAttribute(ModelAttributeBuilder());
		builder.SetCustomAttribute(new CustomAttributeBuilder(_originalTypeAttributeConstructor, new object[] { typeof(OriginalModelStub) }));
		var modelGeneration = builder.CreateType()!;
		AssertAttributesCannotBeRead<TypeLoadException>(modelGeneration);
		AttributeIndex<TypeTagAttribute>(modelGeneration).Should().BeLessThan(AttributeIndex<MetadataUpdateOriginalTypeAttribute>(modelGeneration),
			"the walk must pass the unreadable attribute before it reaches the original type");

		HotReloadService.UpdateApplication(new[] { modelGeneration });

		HotReloadService.TrackedShadowCount.Should().Be(1,
			"an unrelated attribute listed before the original type, that cannot be read, must not hide it");
	}

	[TestMethod]
	public void When_UnreadableModelTypePrecedesModelUpdate_Then_ModelUpdateIsTrackedAndFeedsAreNotified()
	{
		var unreadableModel = CreateModelWithOriginalTypeNamed(_missingTypeInLoadedAssembly);
		var modelGeneration = CreateModelGeneration(originalModel: typeof(OriginalModelStub));
		var delta = new[] { unreadableModel, modelGeneration };
		Type[]? notified = null;
		void OnApplicationUpdated(Type[] types) => notified = types;

		HotReloadService.ApplicationUpdated += OnApplicationUpdated;
		try
		{
			HotReloadService.UpdateApplication(delta);
		}
		finally
		{
			HotReloadService.ApplicationUpdated -= OnApplicationUpdated;
		}

		HotReloadService.TrackedShadowCount.Should().Be(1,
			"the new generation of the other model must still be recorded after the unreadable type");
		notified.Should().BeSameAs(delta, "feeds must still be told about the delta");
	}

	private static Type CreateModelGeneration(Type originalModel)
	{
		var builder = DefineEmittedType();
		builder.SetCustomAttribute(ModelAttributeBuilder());
		builder.SetCustomAttribute(new CustomAttributeBuilder(_originalTypeAttributeConstructor, new object[] { originalModel }));
		return builder.CreateType()!;
	}

	private static Type CreateTypeWithOriginalTypeNamed(string originalTypeName)
	{
		var builder = DefineEmittedType();
		builder.SetCustomAttribute(_originalTypeAttributeConstructor, SingleTypeArgumentBlob(originalTypeName));
		return builder.CreateType()!;
	}

	private static Type CreateModelWithOriginalTypeNamed(string originalTypeName)
	{
		var builder = DefineEmittedType();
		builder.SetCustomAttribute(ModelAttributeBuilder());
		builder.SetCustomAttribute(_originalTypeAttributeConstructor, SingleTypeArgumentBlob(originalTypeName));
		var type = builder.CreateType()!;

		AssertAttributesCannotBeRead<TypeLoadException>(type);
		type.GetCustomAttribute<ModelAttribute>().Should().NotBeNull(
			"the type must pass the model check, so the hot-reload pass reaches its original type");
		return type;
	}

	private static void AssertAttributesCannotBeRead<TException>(Type type)
		where TException : Exception
		=> FluentActions.Invoking(() => type.GetCustomAttributes(inherit: false))
			.Should().Throw<TException>("the test needs a type whose attributes cannot all be read");

	private static int AttributeIndex<TAttribute>(Type type)
		=> type.GetCustomAttributesData().ToList().FindIndex(attribute => attribute.AttributeType == typeof(TAttribute));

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

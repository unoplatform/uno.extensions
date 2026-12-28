using System;

namespace Uno.Extensions.Reactive.Tests.Core.HotReload;

/// <summary>
/// An attribute with a <see cref="Type"/> argument, unrelated to hot reload.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class TypeTagAttribute : Attribute
{
	/// <summary>
	/// Initializes a new instance of the <see cref="TypeTagAttribute"/> class.
	/// </summary>
	/// <param name="tag">The tagged type.</param>
	public TypeTagAttribute(Type tag)
		=> Tag = tag;

	/// <summary>
	/// Gets the tagged type.
	/// </summary>
	public Type Tag { get; }
}

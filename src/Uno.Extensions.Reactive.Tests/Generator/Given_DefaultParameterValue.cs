extern alias ReactiveGenerator;

using System;
using System.Linq;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using FeedsGenerator = ReactiveGenerator::Uno.Extensions.Reactive.Generator.FeedsGenerator;

namespace Uno.Extensions.Reactive.Tests.Generator;

[TestClass]
public class Given_DefaultParameterValue
{
	[TestMethod]
	public void When_PassThroughMethodHasDefaultBooleanParameter_Then_GeneratedCodeCompiles()
	{
		var source = """
			using Uno.Extensions.Reactive;
			using Uno.Extensions.Reactive.Commands;

			[assembly: Uno.Extensions.Reactive.Config.BindableGenerationTool(3)]

			namespace App;

			public partial record MyModel
			{
				[Command(false)]
				public void Export(bool flag = false) { }
			}
			""";

		var compilation = GeneratorTestHelper.CreateCompilation(source);

		CSharpGeneratorDriver
			.Create(new FeedsGenerator())
			.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);

		diagnostics.Should().BeEmpty();
		output.GetDiagnostics()
			.Where(d => d.Severity == DiagnosticSeverity.Error)
			.Should().BeEmpty("the default parameter value must be copied as valid C# to the generated pass-through method");
	}
}

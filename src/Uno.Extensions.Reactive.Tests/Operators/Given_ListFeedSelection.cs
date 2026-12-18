using System;
using System.Collections.Immutable;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Equality;
using Uno.Extensions.Reactive.Core;
using Uno.Extensions.Reactive.Messaging;
using Uno.Extensions.Reactive.Operators;
using Uno.Extensions.Reactive.Testing;

namespace Uno.Extensions.Reactive.Tests.Operators;

[TestClass]
public partial class Given_ListFeedSelection : FeedTests
{
	[TestMethod]
	public async Task When_Single_With_InvalidInitial_And_UpdateSelectionState_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => 15);
		var list = ListFeed.Async(async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection, "sut").Record();

		await sut.WaitForMessages(1);

		await selection.SetAsync(5, CT);

		await sut.Should().BeAsync(r => r
			.Message(Items.Range(10), Error.No, Progress.Final, Selection.Empty)
			.Message(m => m
				.Changed(Changed.Selection)
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(5)))
		);
	}

	[TestMethod]
	public async Task When_Single_With_InvalidInitial_And_UpdateSelectionStateInvalid_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => 15);
		var list = ListFeed.Async(async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection, "sut").Record();

		await sut.WaitForMessages(1);

		await selection.SetAsync(20, CT);

		await sut.Should().BeAsync(r => r
			.Message(Items.Range(10), Error.No, Progress.Final, Selection.Empty)
		);
	}

	[TestMethod]
	public async Task When_Single_With_ValidInitial_And_UpdateSelectionState_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => 1);
		var list = ListFeed.Async(async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection, "sut").Record();

		await sut.WaitForMessages(1);

		await selection.SetAsync(5, CT);

		await sut.Should().BeAsync(r => r
			.Message(m => m
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(1)))
			.Message(m => m
				.Changed(Changed.Selection)
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(5)))
		);
	}

	[TestMethod]
	public async Task When_Single_With_ValidInitial_And_UpdateSelectionStateInvalid_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => 1);
		var list = ListFeed.Async(async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection, "sut").Record();

		await sut.WaitForMessages(1);

		await selection.SetAsync(15, CT);

		await sut.Should().BeAsync(r => r
			.Message(m => m
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(1)))
			.Message(m => m
				.Changed(Changed.Selection)
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Empty))
		);
	}

	[TestMethod]
	public async Task When_Single_With_InvalidInitial_And_UpdateListState_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => 15).Record();
		var list = ListState.Async(this, async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		(await list.TrySelectAsync(5, CT)).Should().Be(true);

		await sut.Should().BeAsync(r => r
			.Message(Items.Range(10), Error.No, Progress.Final, Selection.Empty)
			.Message(m => m
				.Changed(Changed.Selection & MessageAxes.SelectionSource)
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(5)))
		);

		await selection.Should().BeAsync(r => r
			.Message(15, Error.No, Progress.Final)
			.Message(5, Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_Single_With_InvalidInitial_And_UpdateListStateInvalid_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => 15).Record();
		var list = ListState.Async(this, async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		(await list.TrySelectAsync(20, CT)).Should().Be(false);

		await sut.Should().BeAsync(r => r
			.Message(Items.Range(10), Error.No, Progress.Final, Selection.Empty)
		);

		await selection.Should().BeAsync(r => r
			.Message(15, Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_Single_With_ValidInitial_And_UpdateListState_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => 1).Record();
		var list = ListState.Async(this, async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		(await list.TrySelectAsync(5, CT)).Should().Be(true);

		await sut.Should().BeAsync(r => r
			.Message(m => m
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(1)))
			.Message(m => m
				.Changed(Changed.Selection & MessageAxes.SelectionSource)
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(5)))
		);

		await selection.Should().BeAsync(r => r
			.Message(1, Error.No, Progress.Final)
			.Message(5, Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_Single_With_ValidInitial_And_UpdateListStateInvalid_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => 1).Record();
		var list = ListState.Async(this, async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		(await list.TrySelectAsync(15, CT)).Should().Be(false);

		await sut.Should().BeAsync(r => r
			.Message(m => m
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(1)))
		);

		await selection.Should().BeAsync(r => r
			.Message(1, Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_Single_With_InvalidInitial_And_UpdateSutState_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => 15).Record();
		var list = ListState.Async(this, async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		(await sut.Feed.TrySelectAsync(5, CT)).Should().Be(true);

		await sut.Should().BeAsync(r => r
			.Message(Items.Range(10), Error.No, Progress.Final, Selection.Empty)
			.Message(m => m
				.Changed(Changed.Selection & MessageAxes.SelectionSource)
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(5)))
		);

		await selection.Should().BeAsync(r => r
			.Message(15, Error.No, Progress.Final)
			.Message(5, Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_Single_With_InvalidInitial_And_UpdateSutStateInvalid_Then_ListStateNotUpdated()
	{
		var selection = State.Value(this, () => 15).Record();
		var list = ListState.Async(this, async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		(await sut.Feed.TrySelectAsync(20, CT)).Should().Be(false);

		await sut.Should().BeAsync(r => r
			.Message(Items.Range(10), Error.No, Progress.Final, Selection.Empty)
		);

		await selection.Should().BeAsync(r => r
			.Message(15, Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_Single_With_ValidInitial_And_UpdateSutState_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => 1).Record();
		var list = ListState.Async(this, async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		(await sut.Feed.TrySelectAsync(5, CT)).Should().Be(true);

		await sut.Should().BeAsync(r => r
			.Message(m => m
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(1)))
			.Message(m => m
				.Changed(Changed.Selection & MessageAxes.SelectionSource)
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(5)))
		);

		await selection.Should().BeAsync(r => r
			.Message(1, Error.No, Progress.Final)
			.Message(5, Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_Single_With_ValidInitial_And_UpdateSutStateInvalid_Then_ListStateNotUpdated()
	{
		var selection = State.Value(this, () => 1).Record();
		var list = ListState.Async(this, async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		(await sut.Feed.TrySelectAsync(15, CT)).Should().Be(false);

		await sut.Should().BeAsync(r => r
			.Message(m => m
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(1)))
		);

		await selection.Should().BeAsync(r => r
			.Message(1, Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_Multiple_With_InvalidInitial_And_UpdateSelectionState_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => ImmutableList.Create(15) as IImmutableList<int>);
		var list = ListFeed.Async(async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection, "sut").Record();

		await sut.WaitForMessages(1);

		await selection.UpdateAsync(_ => ImmutableList.Create(5), CT);

		await sut.Should().BeAsync(r => r
			.Message(Items.Range(10), Error.No, Progress.Final, Selection.Empty)
			.Message(m => m
				.Changed(Changed.Selection)
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(5)))
		);
	}

	[TestMethod]
	public async Task When_Multiple_With_InvalidInitial_And_UpdateSelectionStateInvalid_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => ImmutableList.Create(15) as IImmutableList<int>);
		var list = ListFeed.Async(async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection, "sut").Record();

		await sut.WaitForMessages(1);

		await selection.UpdateAsync(_ => ImmutableList.Create(20), CT);

		await sut.Should().BeAsync(r => r
			.Message(Items.Range(10), Error.No, Progress.Final, Selection.Empty)
		);
	}

	[TestMethod]
	public async Task When_Multiple_With_ValidInitial_And_UpdateSelectionState_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => ImmutableList.Create(1) as IImmutableList<int>).Record();
		var list = ListFeed.Async(async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		await selection.Feed.UpdateAsync(_ => ImmutableList.Create(5), CT);

		await sut.Should().BeAsync(r => r
			.Message(m => m
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(1)))
			.Message(m => m
				.Changed(Changed.Selection)
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(5)))
		);
	}

	[TestMethod]
	public async Task When_Multiple_With_ValidInitial_And_UpdateSelectionStateInvalid_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => ImmutableList.Create(1) as IImmutableList<int>).Record();
		var list = ListFeed.Async(async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		await selection.Feed.UpdateAsync(_ => ImmutableList.Create(15), CT);

		await sut.Should().BeAsync(r => r
			.Message(m => m
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(1)))
			.Message(m => m
				.Changed(Changed.Selection)
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Empty))
		);
	}

	[TestMethod]
	public async Task When_Multiple_With_InvalidInitial_And_UpdateListState_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => ImmutableList.Create(15) as IImmutableList<int>).Record();
		var list = ListState.Async(this, async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		(await list.TrySelectAsync(5, CT)).Should().Be(true);

		await sut.Should().BeAsync(r => r
			.Message(Items.Range(10), Error.No, Progress.Final, Selection.Empty)
			.Message(m => m
				.Changed(Changed.Selection & MessageAxes.SelectionSource)
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(5)))
		);

		await selection.Should().BeAsync(r => r
			.Message(Items.Some(15), Error.No, Progress.Final)
			.Message(Items.Some(5), Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_Multiple_With_InvalidInitial_And_UpdateListStateInvalid_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => ImmutableList.Create(15) as IImmutableList<int>).Record();
		var list = ListState.Async(this, async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		(await list.TrySelectAsync(20, CT)).Should().Be(false);

		await sut.Should().BeAsync(r => r
			.Message(Items.Range(10), Error.No, Progress.Final, Selection.Empty)
		);

		await selection.Should().BeAsync(r => r
			.Message(Items.Some(15), Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_Multiple_With_ValidInitial_And_UpdateListState_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => ImmutableList.Create(1) as IImmutableList<int>).Record();
		var list = ListState.Async(this, async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		(await list.TrySelectAsync(5, CT)).Should().Be(true);

		await sut.Should().BeAsync(r => r
			.Message(m => m
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(1)))
			.Message(m => m
				.Changed(Changed.Selection & MessageAxes.SelectionSource)
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(5)))
		);

		await selection.Should().BeAsync(r => r
			.Message(Items.Some(1), Error.No, Progress.Final)
			.Message(Items.Some(5), Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_Multiple_With_ValidInitial_And_UpdateListStateInvalid_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => ImmutableList.Create(1) as IImmutableList<int>).Record();
		var list = ListState.Async(this, async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		(await list.TrySelectAsync(15, CT)).Should().Be(false);

		await sut.Should().BeAsync(r => r
			.Message(m => m
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(1)))
		);

		await selection.Should().BeAsync(r => r
			.Message(Items.Some(1), Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_Multiple_With_InvalidInitial_And_UpdateSutState_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => ImmutableList.Create(15) as IImmutableList<int>).Record();
		var list = ListState.Async(this, async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		(await sut.Feed.TrySelectAsync(5, CT)).Should().Be(true);

		await sut.Should().BeAsync(r => r
			.Message(Items.Range(10), Error.No, Progress.Final, Selection.Empty)
			.Message(m => m
				.Changed(Changed.Selection & MessageAxes.SelectionSource)
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(5)))
		);

		await selection.Should().BeAsync(r => r
			.Message(Items.Some(15), Error.No, Progress.Final)
			.Message(Items.Some(5), Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_Multiple_With_InvalidInitial_And_UpdateSutStateInvalid_Then_ListStateNotUpdated()
	{
		var selection = State.Value(this, () => ImmutableList.Create(15) as IImmutableList<int>).Record();
		var list = ListState.Async(this, async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		(await sut.Feed.TrySelectAsync(20, CT)).Should().Be(false);

		await sut.Should().BeAsync(r => r
			.Message(Items.Range(10), Error.No, Progress.Final, Selection.Empty)
		);

		await selection.Should().BeAsync(r => r
			.Message(Items.Some(15), Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_Multiple_With_ValidInitial_And_UpdateSutState_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => ImmutableList.Create(1) as IImmutableList<int>).Record();
		var list = ListState.Async(this, async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		(await sut.Feed.TrySelectAsync(5, CT)).Should().Be(true);

		await sut.Should().BeAsync(r => r
			.Message(m => m
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(1)))
			.Message(m => m
				.Changed(Changed.Selection & MessageAxes.SelectionSource)
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(5)))
		);

		await selection.Should().BeAsync(r => r
			.Message(Items.Some(1), Error.No, Progress.Final)
			.Message(Items.Some(5), Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_Multiple_With_ValidInitial_And_UpdateSutStateInvalid_Then_ListStateNotUpdated()
	{
		var selection = State.Value(this, () => ImmutableList.Create(1) as IImmutableList<int>).Record();
		var list = ListState.Async(this, async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		(await sut.Feed.TrySelectAsync(15, CT)).Should().Be(false);

		await sut.Should().BeAsync(r => r
			.Message(m => m
				.Current(Items.Range(10), Error.No, Progress.Final, Selection.Items(1)))
		);

		await selection.Should().BeAsync(r => r
			.Message(Items.Some(1), Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_ProjectedSingle_With_InvalidInitial_And_UpdateSelectionState_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => new MyAggregateRoot(15));
		var items = Enumerable.Range(0, 10).Select(i => new MyEntity(i)).ToImmutableList();
		var list = ListFeed.Async(async _ => items);
		var sut = list.Selection(selection, e => e.MyEntityKey).Record();

		await sut.WaitForMessages(1);

		await selection.UpdateAsync(_ => new MyAggregateRoot(5), CT);

		await sut.Should().BeAsync(r => r
			.Message(items, Error.No, Progress.Final, Selection.Empty)
			.Message(m => m
				.Changed(Changed.Selection)
				.Current(items, Error.No, Progress.Final, Selection.Items(new MyEntity(5))))
		);
	}

	[TestMethod]
	public async Task When_ProjectedSingle_With_InvalidInitial_And_UpdateSelectionStateInvalid_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => new MyAggregateRoot(15));
		var items = Enumerable.Range(0, 10).Select(i => new MyEntity(i)).ToImmutableList();
		var list = ListFeed.Async(async _ => items);
		var sut = list.Selection(selection, e => e.MyEntityKey).Record();

		await sut.WaitForMessages(1);

		await selection.UpdateAsync(_ => new MyAggregateRoot(20), CT);

		await sut.Should().BeAsync(r => r
			.Message(items, Error.No, Progress.Final, Selection.Empty)
		);
	}

	[TestMethod]
	public async Task When_ProjectedSingle_With_ValidInitial_And_UpdateSelectionState_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => new MyAggregateRoot(1));
		var items = Enumerable.Range(0, 10).Select(i => new MyEntity(i)).ToImmutableList();
		var list = ListFeed.Async(async _ => items);
		var sut = list.Selection(selection, e => e.MyEntityKey).Record();

		await sut.WaitForMessages(1);

		await selection.UpdateAsync(_ => new MyAggregateRoot(5), CT);

		await sut.Should().BeAsync(r => r
			.Message(m => m
				.Current(items, Error.No, Progress.Final, Selection.Items(new MyEntity(1))))
			.Message(m => m
				.Changed(Changed.Selection)
				.Current(items, Error.No, Progress.Final, Selection.Items(new MyEntity(5))))
		);
	}

	[TestMethod]
	public async Task When_ProjectedSingle_With_ValidInitial_And_UpdateSelectionStateInvalid_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => new MyAggregateRoot(1));
		var items = Enumerable.Range(0, 10).Select(i => new MyEntity(i)).ToImmutableList();
		var list = ListFeed.Async(async _ => items);
		var sut = list.Selection(selection, e => e.MyEntityKey).Record();

		await sut.WaitForMessages(1);

		await selection.UpdateAsync(_ => new MyAggregateRoot(15), CT);

		await sut.Should().BeAsync(r => r
			.Message(m => m
				.Current(items, Error.No, Progress.Final, Selection.Items(new MyEntity(1))))
			.Message(m => m
				.Changed(Changed.Selection)
				.Current(items, Error.No, Progress.Final, Selection.Empty))
		);
	}

	[TestMethod]
	public async Task When_ProjectedSingle_With_InvalidInitial_And_UpdateListState_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => new MyAggregateRoot(15)).Record();
		var items = Enumerable.Range(0, 10).Select(i => new MyEntity(i)).ToImmutableList();
		var list = ListState.Async(this, async _ => items);
		var sut = list.Selection(selection.Feed, e => e.MyEntityKey).Record();

		await sut.WaitForMessages(1);

		(await list.TrySelectAsync(new MyEntity(5), CT)).Should().Be(true);

		await sut.Should().BeAsync(r => r
			.Message(items, Error.No, Progress.Final, Selection.Empty)
			.Message(m => m
				.Changed(Changed.Selection & MessageAxes.SelectionSource)
				.Current(items, Error.No, Progress.Final, Selection.Items(new MyEntity(5))))
		);

		await selection.Should().BeAsync(r => r
			.Message(new MyAggregateRoot(15), Error.No, Progress.Final)
			.Message(new MyAggregateRoot(5), Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_ProjectedSingle_With_InvalidInitial_And_UpdateListStateInvalid_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => new MyAggregateRoot(15)).Record();
		var items = Enumerable.Range(0, 10).Select(i => new MyEntity(i)).ToImmutableList();
		var list = ListState.Async(this, async _ => items);
		var sut = list.Selection(selection.Feed, e => e.MyEntityKey).Record();

		await sut.WaitForMessages(1);

		(await list.TrySelectAsync(new MyEntity(20), CT)).Should().Be(false);

		await sut.Should().BeAsync(r => r
			.Message(items, Error.No, Progress.Final, Selection.Empty)
		);

		await selection.Should().BeAsync(r => r
			.Message(new MyAggregateRoot(15), Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_ProjectedSingle_With_ValidInitial_And_UpdateListState_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => new MyAggregateRoot(1)).Record();
		var items = Enumerable.Range(0, 10).Select(i => new MyEntity(i)).ToImmutableList();
		var list = ListState.Async(this, async _ => items);
		var sut = list.Selection(selection.Feed, e => e.MyEntityKey).Record();

		await sut.WaitForMessages(1);

		(await list.TrySelectAsync(new MyEntity(5), CT)).Should().Be(true);

		await sut.Should().BeAsync(r => r
			.Message(m => m
				.Current(items, Error.No, Progress.Final, Selection.Items(new MyEntity(1))))
			.Message(m => m
				.Changed(Changed.Selection & MessageAxes.SelectionSource)
				.Current(items, Error.No, Progress.Final, Selection.Items(new MyEntity(5))))
		);

		await selection.Should().BeAsync(r => r
			.Message(new MyAggregateRoot(1), Error.No, Progress.Final)
			.Message(new MyAggregateRoot(5), Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_ProjectedSingle_With_ValidInitial_And_UpdateListStateInvalid_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => new MyAggregateRoot(1)).Record();
		var items = Enumerable.Range(0, 10).Select(i => new MyEntity(i)).ToImmutableList();
		var list = ListState.Async(this, async _ => items);
		var sut = list.Selection(selection.Feed, e => e.MyEntityKey).Record();

		await sut.WaitForMessages(1);

		(await list.TrySelectAsync(new MyEntity(15), CT)).Should().Be(false);

		await sut.Should().BeAsync(r => r
			.Message(m => m
				.Current(items, Error.No, Progress.Final, Selection.Items(new MyEntity(1))))
		);

		await selection.Should().BeAsync(r => r
			.Message(new MyAggregateRoot(1), Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_ProjectedSingle_With_InvalidInitial_And_UpdateSutState_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => new MyAggregateRoot(15)).Record();
		var items = Enumerable.Range(0, 10).Select(i => new MyEntity(i)).ToImmutableList();
		var list = ListState.Async(this, async _ => items);
		var sut = list.Selection(selection.Feed, e => e.MyEntityKey).Record();

		await sut.WaitForMessages(1);

		(await sut.Feed.TrySelectAsync(new MyEntity(5), CT)).Should().Be(true);

		await sut.Should().BeAsync(r => r
			.Message(items, Error.No, Progress.Final, Selection.Empty)
			.Message(m => m
				.Changed(Changed.Selection & MessageAxes.SelectionSource)
				.Current(items, Error.No, Progress.Final, Selection.Items(new MyEntity(5))))
		);

		await selection.Should().BeAsync(r => r
			.Message(new MyAggregateRoot(15), Error.No, Progress.Final)
			.Message(new MyAggregateRoot(5), Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_ProjectedSingle_With_InvalidInitial_And_UpdateSutStateInvalid_Then_ListStateNotUpdated()
	{
		var selection = State.Value(this, () => new MyAggregateRoot(15)).Record();
		var items = Enumerable.Range(0, 10).Select(i => new MyEntity(i)).ToImmutableList();
		var list = ListState.Async(this, async _ => items);
		var sut = list.Selection(selection.Feed, e => e.MyEntityKey).Record();

		await sut.WaitForMessages(1);

		(await sut.Feed.TrySelectAsync(new MyEntity(20), CT)).Should().Be(false);

		await sut.Should().BeAsync(r => r
			.Message(items, Error.No, Progress.Final, Selection.Empty)
		);

		await selection.Should().BeAsync(r => r
			.Message(new MyAggregateRoot(15), Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_ProjectedSingle_With_ValidInitial_And_UpdateSutState_Then_ListStateUpdated()
	{
		var selection = State.Value(this, () => new MyAggregateRoot(1)).Record();
		var items = Enumerable.Range(0, 10).Select(i => new MyEntity(i)).ToImmutableList();
		var list = ListState.Async(this, async _ => items);
		var sut = list.Selection(selection.Feed, e => e.MyEntityKey).Record();

		await sut.WaitForMessages(1);

		(await sut.Feed.TrySelectAsync(new MyEntity(5), CT)).Should().Be(true);

		await sut.Should().BeAsync(r => r
			.Message(m => m
				.Current(items, Error.No, Progress.Final, Selection.Items(new MyEntity(1))))
			.Message(m => m
				.Changed(Changed.Selection & MessageAxes.SelectionSource)
				.Current(items, Error.No, Progress.Final, Selection.Items(new MyEntity(5))))
		);

		await selection.Should().BeAsync(r => r
			.Message(new MyAggregateRoot(1), Error.No, Progress.Final)
			.Message(new MyAggregateRoot(5), Error.No, Progress.Final)
		);
	}

	[TestMethod]
	public async Task When_ProjectedSingle_With_ValidInitial_And_UpdateSutStateInvalid_Then_ListStateNotUpdated()
	{
		var selection = State.Value(this, () => new MyAggregateRoot(1)).Record();
		var items = Enumerable.Range(0, 10).Select(i => new MyEntity(i)).ToImmutableList();
		var list = ListState.Async(this, async _ => items);
		var sut = list.Selection(selection.Feed, e => e.MyEntityKey).Record();

		await sut.WaitForMessages(1);

		(await sut.Feed.TrySelectAsync(new MyEntity(15), CT)).Should().Be(false);

		await sut.Should().BeAsync(r => r
			.Message(m => m
				.Current(items, Error.No, Progress.Final, Selection.Items(new MyEntity(1))))
		);

		await selection.Should().BeAsync(r => r
			.Message(new MyAggregateRoot(1), Error.No, Progress.Final)
		);
	}

	public partial record MyEntity(int Key) : IKeyed<int>;

	public partial record MyAggregateRoot
	{
		public MyAggregateRoot()
		{
		}

		public MyAggregateRoot(int key)
		{
			MyEntityKey = key;
		}

		public int? MyEntityKey { get; init; }
	}

	[TestMethod]
	public async Task When_AddAsyncThenTrySelectAsync_Then_SelectionStateDoesNotReceiveIntermediateNone()
	{
		// This test verifies the fix for issue #2942
		// When AddAsync is called followed by TrySelectAsync, the selection state's
		// ForEach callback should only fire with the selected value, not with null first

		var selection = State<int>.Empty(this).Record();
		var list = ListState.Async(this, async _ => ImmutableList<int>.Empty);
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		// Add an item to the list and then select it
		await list.AddAsync(42, CT);
		await list.TrySelectAsync(42, CT);

		// The selection state should only get the selected value (42), not None/null first
		await selection.Should().BeAsync(r => r
			.Message(Data.None, Error.No, Progress.Final)  // Initial empty state
			.Message(42, Error.No, Progress.Final)         // Selected value (should not have intermediate None)
		);

		await sut.Should().BeAsync(r => r
			.Message(Data.None, Error.No, Progress.Final, Selection.Empty)
			.Message(m => m
				.Changed(Changed.Data)
				.Current(Items.Some(42), Error.No, Progress.Final, Selection.Empty))
			.Message(m => m
				.Changed(Changed.Selection & MessageAxes.SelectionSource)
				.Current(Items.Some(42), Error.No, Progress.Final, Selection.Items(42)))
		);
	}

	[TestMethod]
	public async Task When_AddAsyncThenTrySelectAsync_WithInitialData_Then_SelectionStateDoesNotReceiveIntermediateNone()
	{
		// Same as above but with an initial list that already has data

		var selection = State<int>.Empty(this).Record();
		var list = ListState.Async(this, async _ => Enumerable.Range(0, 5).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut").Record();

		await sut.WaitForMessages(1);

		// Add an item to the list and then select it
		await list.AddAsync(42, CT);
		await list.TrySelectAsync(42, CT);

		// The selection state should only get the selected value (42), not None/null first
		await selection.Should().BeAsync(r => r
			.Message(Data.None, Error.No, Progress.Final)  // Initial empty state
			.Message(42, Error.No, Progress.Final)         // Selected value (should not have intermediate None)
		);

		await sut.Should().BeAsync(r => r
			.Message(Items.Range(5), Error.No, Progress.Final, Selection.Empty)
			.Message(m => m
				.Changed(Changed.Data)
				.Current(Items.Some(0, 1, 2, 3, 4, 42), Error.No, Progress.Final, Selection.Empty))
			.Message(m => m
				.Changed(Changed.Selection & MessageAxes.SelectionSource)
				.Current(Items.Some(0, 1, 2, 3, 4, 42), Error.No, Progress.Final, Selection.Items(42)))
		);
	}

	[TestMethod]
	public async Task When_SelectedFromList_And_SourceRefreshed_Then_SelectionKept()
	{
		// https://github.com/unoplatform/uno.extensions/issues/3258
		var selection = State<int>.Empty(this).Record();
		var list = ListFeed.Async(async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut");
		var result = sut.Record();

		await result.WaitForMessages(1);
		(await sut.TrySelectAsync(5, CT)).Should().BeTrue();
		await selection.WaitForMessages(2);

		(await sut.TryRefreshAsync(CT)).Should().BeTrue();
		await result.WaitForMessages(3);

		result.Last().Current.GetSelectionInfo().Should().Be(SelectionInfo.Single(5));
		// The selection state must not get a None written back while the list reloads.
		await selection.Should().BeAsync(r => r
			.Message(Data.None, Error.No, Progress.Final)
			.Message(5, Error.No, Progress.Final));
	}

	[TestMethod]
	public async Task When_SelectedFromList_And_NextPageLoaded_Then_SelectionKept()
	{
		var selection = State<int>.Empty(this).Record();
		var list = ListFeed.PaginatedAsync<int>(async (page, _) => Enumerable.Range((int)page.CurrentCount, 20).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut");
		var result = sut.Record();

		await result.WaitForMessages(1);
		(await sut.TrySelectAsync(5, CT)).Should().BeTrue();
		await selection.WaitForMessages(2);

		sut.Requests.RequestMoreItems(20);
		await result.WaitForMessages(3);

		result.Last().Current.Data.SomeOrDefault().Should().HaveCount(40);
		result.Last().Current.GetSelectionInfo().Should().Be(SelectionInfo.Single(5));
		// The selection state must not get a None written back while the list reloads.
		await selection.Should().BeAsync(r => r
			.Message(Data.None, Error.No, Progress.Final)
			.Message(5, Error.No, Progress.Final));
	}

	[TestMethod]
	public async Task When_SelectedFromList_And_SourceRefreshedBeforeSelectionReachesState_Then_SelectionKept()
	{
		var selection = State<int>.Empty(this).Record();
		var heldSelection = new HeldUpdatesState<int>(selection.Feed);
		var list = ListFeed.Async(async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, heldSelection, "sut");
		var result = sut.Record();

		await result.WaitForMessages(1);
		(await sut.TrySelectAsync(5, CT)).Should().BeTrue();

		(await sut.TryRefreshAsync(CT)).Should().BeTrue();
		await result.WaitForMessages(3);

		result.Last().Current.GetSelectionInfo().Should().Be(SelectionInfo.Single(5));

		heldSelection.Release();
		await selection.Should().BeAsync(r => r
			.Message(Data.None, Error.No, Progress.Final)
			.Message(5, Error.No, Progress.Final));
	}

	[TestMethod]
	public async Task When_SelectedFromList_And_NextPageLoadedBeforeSelectionReachesState_Then_SelectionKept()
	{
		var selection = State<int>.Empty(this).Record();
		var heldSelection = new HeldUpdatesState<int>(selection.Feed);
		var list = ListFeed.PaginatedAsync<int>(async (page, _) => Enumerable.Range((int)page.CurrentCount, 20).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, heldSelection, "sut");
		var result = sut.Record();

		await result.WaitForMessages(1);
		(await sut.TrySelectAsync(5, CT)).Should().BeTrue();

		sut.Requests.RequestMoreItems(20);
		await result.WaitForMessages(3);

		result.Last().Current.Data.SomeOrDefault().Should().HaveCount(40);
		result.Last().Current.GetSelectionInfo().Should().Be(SelectionInfo.Single(5));

		heldSelection.Release();
		await selection.Should().BeAsync(r => r
			.Message(Data.None, Error.No, Progress.Final)
			.Message(5, Error.No, Progress.Final));
	}

	[TestMethod]
	public async Task When_SelectedFromList_Then_SelectedFromState_Then_StateSelectionApplied()
	{
		var selection = State<int>.Empty(this).Record();
		var list = ListFeed.Async(async _ => Enumerable.Range(0, 10).ToImmutableList());
		var sut = ListFeedSelection<int>.Create(list, selection.Feed, "sut");
		var result = sut.Record();

		await result.WaitForMessages(1);
		(await sut.TrySelectAsync(5, CT)).Should().BeTrue();
		await selection.WaitForMessages(2);

		// The list selection is a volatile update, re-applied when the state's selection replaces the previous one.
		await selection.Feed.UpdateMessageAsync(m => m.Data(Option.Some(7)), CT);
		await result.WaitForMessages(3);

		result.Last().Current.GetSelectionInfo().Should().Be(SelectionInfo.Single(7));
	}

	/// <summary>
	/// A state which holds the updates pushed to it until <see cref="Release"/>, so a test decides when a selection made on the list reaches the selection state.
	/// </summary>
	private sealed class HeldUpdatesState<T>(IState<T> inner) : IState<T>, IStateImpl
	{
		private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public SourceContext Context => ((IStateImpl)inner).Context;

		public IRequestSource Requests => inner.Requests;

		public void Release() => _released.TrySetResult();

		public IAsyncEnumerable<Message<T>> GetSource(SourceContext context, CancellationToken ct = default)
			=> inner.GetSource(context, ct);

		public async ValueTask UpdateMessageAsync(Action<MessageBuilder<T>> updater, CancellationToken ct = default)
		{
			await _released.Task.WaitAsync(ct);
			await inner.UpdateMessageAsync(updater, ct);
		}

		public ValueTask DisposeAsync() => inner.DisposeAsync();
	}
}

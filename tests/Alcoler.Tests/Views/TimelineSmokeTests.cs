using System;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Linq;
using System.Text.Json;
using Alcoler.Contracts.Conversation;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Tools;
using Alcoler.Controls;
using Alcoler.Stores;
using Alcoler.Ui;
using Alcoler.ViewModel;
using Alcoler.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Rendering.Composition;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;
using Assert = Xunit.Assert;

namespace Alcoler.Tests.Views;

public class TimelineSmokeTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private Window? _window;

    [AvaloniaFact]
    public void TimelineView_RendersEachRowKind()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 900, 1000);
        try
        {
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(),
            [
                new RowAppended(new UserMessageRow("u1", "hello timeline", DateTimeOffset.UtcNow)),
                new RowAppended(new AssistantMessageRow("a1", StrongId.NewMessageId(),
                [
                    new ReasoningPart(StrongId.NewPartId(), "pondering the request"),
                    new TextPart(StrongId.NewPartId(), "# Title\n\nassistant body"),
                ], IsStreaming: true, At: DateTimeOffset.UtcNow)),
                new RowAppended(new ToolCallRow("t1", StrongId.NewToolCallId(), "Bash",
                    JsonDocument.Parse("{\"command\":\"ls\"}").RootElement, ToolCallStatus.Running,
                    Output: null, IsError: false, Duration: null, StartedAt: DateTimeOffset.UtcNow)),
                new RowAppended(new SystemNoticeRow("n1", "compact", "context compacted")),
            ], Reset: false));
            Pump();

            var descendants = view.GetVisualDescendants().ToList();
            Assert.Contains(descendants, d => d is SelectableTextBlock { Text: "hello timeline" });

            var fragment = Assert.Single(descendants.OfType<ConversationMarkdownFragment>());
            Assert.Equal("# Title\n\n", fragment.Markdown);
            Assert.Contains(descendants, d => d is SelectableTextBlock { Text: "assistant body", Classes: var classes }
                && classes.Contains("streamingTail"));

            Assert.Single(descendants.OfType<Expander>());
            // A collapsed reasoning block keeps its header but not the joined body;
            // expanding materializes it on demand.
            Assert.DoesNotContain(view.GetLogicalDescendants(),
                d => d is SelectableTextBlock { Text: "pondering the request" });
            var assistant = Assert.IsType<AssistantMessageItemViewModel>(viewModel.Items[1]);
            assistant.IsReasoningExpanded = true;
            Pump();
            Assert.Contains(view.GetVisualDescendants(),
                d => d is SelectableTextBlock { Text: "pondering the request" });

            Assert.Contains(descendants, d => d is TextBlock { Text: "Running" });
            Assert.Contains(descendants, d => d is TextBlock { Text: "context compacted" });
            Assert.Contains(descendants, d => d is TextBlock { Text: "Context" });

            var caret = Assert.Single(descendants.OfType<Rectangle>(),
                r => r.Classes.Contains("streamingCaret"));
            Assert.True(caret.IsVisible);
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task StreamingCaret_AnimatesOnlyWhileStreamingAndRestarts()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 900, 600);
        try
        {
            var row = new AssistantMessageRow("a1", StrongId.NewMessageId(),
                [new TextPart(StrongId.NewPartId(), "Assistant response")],
                IsStreaming: false, At: DateTimeOffset.UtcNow);
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(),
                [new RowAppended(row)], Reset: false));
            await RenderAsync(window);

            var caret = Assert.Single(view.GetVisualDescendants().OfType<Rectangle>(),
                rectangle => rectangle.Classes.Contains("streamingCaret"));
            Assert.False(caret.IsVisible);
            Assert.False(caret.IsAnimating(Visual.OpacityProperty));

            var revision = 1;
            foreach (var streaming in new[] { true, false, true, false })
            {
                viewModel.ApplyUpdate(new ProjectionUpdate(++revision,
                    TestSnapshots.State(streaming ? TurnPhase.Streaming : TurnPhase.Idle),
                    [new RowUpserted(row with { IsStreaming = streaming })], Reset: false));
                await RenderAsync(window);

                Assert.Same(caret, Assert.Single(view.GetVisualDescendants().OfType<Rectangle>(),
                    rectangle => rectangle.Classes.Contains("streamingCaret")));
                Assert.Equal(streaming, caret.IsVisible);
                Assert.Equal(streaming, caret.Classes.Contains("running"));
                Assert.Equal(streaming, caret.IsAnimating(Visual.OpacityProperty));
            }
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public void CompletedTurn_FoldsBehindSummaryHeaderAndExpands()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 900, 800);
        try
        {
            var started = DateTimeOffset.UtcNow.AddSeconds(-5);
            var rows = new ConversationRow[]
            {
                new UserMessageRow("u1", "do the thing", started),
                new ToolCallRow("t1", StrongId.NewToolCallId(), "Bash",
                    JsonSerializer.SerializeToElement(new { command = "ls" }), ToolCallStatus.Succeeded,
                    null, false, TimeSpan.FromSeconds(1), started.AddSeconds(1)),
                new AssistantMessageRow("a1", StrongId.NewMessageId(),
                    [new TextPart(StrongId.NewPartId(), "final answer")], false, started.AddSeconds(3)),
            };
            var streaming = TestSnapshots.State(TurnPhase.Streaming);
            viewModel.ApplyUpdate(new ProjectionUpdate(1, streaming, [], Reset: true, ResetRows: rows));
            var idle = TestSnapshots.State();
            viewModel.ApplyUpdate(new ProjectionUpdate(2, idle, [new StatePatched(idle)], Reset: false));
            Pump();

            var anchor = Assert.IsType<UserMessageItemViewModel>(viewModel.Items[0]);
            Assert.True(anchor.HasTurnSummary);
            var header = Assert.Single(view.GetVisualDescendants().OfType<Button>(),
                button => ReferenceEquals(button.DataContext, anchor) && button.Classes.Contains("turnSummaryRow"));
            Assert.True(header.IsEffectivelyVisible);
            Assert.Contains(header.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == anchor.TurnSummaryText);
            var final = Assert.Single(view.GetVisualDescendants().OfType<ConversationMarkdown>());
            Assert.True(final.IsEffectivelyVisible);
            Assert.Equal("final answer", final.Markdown);
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "ls");

            var point = header.TranslatePoint(new Point(header.Bounds.Width / 2, header.Bounds.Height / 2), window)!.Value;
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Pump();

            Assert.True(anchor.IsTurnExpanded);
            Assert.False(viewModel.Items[1].IsFolded);
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "ls");
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData(420)]
    [InlineData(900)]
    [InlineData(1280)]
    public void UserMessage_MixedCjkAndLatinKeepsEveryCharacter(double width)
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, width, 600);
        try
        {
            const string text = "实现这个方案，对齐zcode";
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(),
                [new RowAppended(new UserMessageRow("u1", text, DateTimeOffset.UtcNow))], Reset: false));
            Pump();

            foreach (var nextWidth in new[] { width, 620, 900, width })
            {
                window.Width = nextWidth;
                Pump();

                var block = Assert.Single(view.GetVisualDescendants().OfType<SelectableTextBlock>(),
                    control => control.Text == text);
                var line = Assert.Single(block.TextLayout.TextLines);
                Assert.Equal(text, string.Concat(line.TextRuns.OfType<ShapedTextRun>().Select(run => run.Text.ToString())));
                Assert.True(block.TextLayout.Height <= block.Bounds.Height);
                block.SelectionStart = 0;
                block.SelectionEnd = text.Length;
                Assert.Equal(text, block.SelectedText);
            }
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public void UserMessage_WrappedTextRemainsCompleteAfterResize()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 420, 900);
        try
        {
            var text = string.Join(" ", Enumerable.Repeat("实现这个方案，对齐zcode", 12));
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(),
                [new RowAppended(new UserMessageRow("u1", text, DateTimeOffset.UtcNow))], Reset: false));
            Pump();

            foreach (var width in new[] { 420, 900, 620, 420 })
            {
                window.Width = width;
                Pump();

                var block = Assert.Single(view.GetVisualDescendants().OfType<SelectableTextBlock>(),
                    control => control.Text == text);
                Assert.True(block.TextLayout.TextLines.Count > 1);
                Assert.Equal(text, string.Concat(block.TextLayout.TextLines
                    .SelectMany(line => line.TextRuns).OfType<ShapedTextRun>().Select(run => run.Text.ToString())));
                Assert.True(block.TextLayout.Height <= block.Bounds.Height);
            }
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public void StreamingUpserts_AppendChunksWithoutRebuildingEarlierContent()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 600, 800);
        try
        {
            var id = StrongId.NewMessageId();
            var row = new AssistantMessageRow("a1", id,
                [new TextPart(StrongId.NewPartId(), "First paragraph.\n\nSecond paragraph.\n\nTail")],
                IsStreaming: true, At: DateTimeOffset.UtcNow);
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(TurnPhase.Streaming),
                [new RowAppended(row)], Reset: false));
            Pump();

            var chunks = view.GetVisualDescendants().OfType<ConversationMarkdownFragment>().ToArray();
            Assert.Equal(2, chunks.Length);
            var firstChunk = chunks[0];

            var continued = row with
            {
                Parts = [new TextPart(StrongId.NewPartId(), "First paragraph.\n\nSecond paragraph.\n\nTail continues.")],
            };
            viewModel.ApplyUpdate(new ProjectionUpdate(2, TestSnapshots.State(TurnPhase.Streaming),
                [new RowUpserted(continued)], Reset: false));
            Pump();

            var unchanged = view.GetVisualDescendants().OfType<ConversationMarkdownFragment>().ToArray();
            Assert.Equal(2, unchanged.Length);
            Assert.Same(firstChunk, unchanged[0]);
            Assert.Contains(view.GetVisualDescendants().OfType<SelectableTextBlock>(),
                block => block.Classes.Contains("streamingTail") && block.Text == "Tail continues.");

            var extended = row with
            {
                Parts =
                [
                    new TextPart(StrongId.NewPartId(),
                        "First paragraph.\n\nSecond paragraph.\n\nTail continues.\n\nFinal paragraph."),
                ],
            };
            viewModel.ApplyUpdate(new ProjectionUpdate(3, TestSnapshots.State(TurnPhase.Streaming),
                [new RowUpserted(extended)], Reset: false));
            Pump();

            var appended = view.GetVisualDescendants().OfType<ConversationMarkdownFragment>().ToArray();
            Assert.Equal(3, appended.Length);
            Assert.Same(firstChunk, appended[0]);
            Assert.Contains(view.GetVisualDescendants().OfType<SelectableTextBlock>(),
                block => block.Classes.Contains("streamingTail") && block.Text == "Final paragraph.");

            viewModel.ApplyUpdate(new ProjectionUpdate(4, TestSnapshots.State(),
                [new RowUpserted(extended with { IsStreaming = false })], Reset: false));
            Pump();

            Assert.Empty(view.GetVisualDescendants().OfType<ConversationMarkdownFragment>());
            var final = Assert.Single(view.GetVisualDescendants().OfType<ConversationMarkdown>());
            Assert.True(final.IsEffectivelyVisible);
            Assert.Equal("First paragraph.\n\nSecond paragraph.\n\nTail continues.\n\nFinal paragraph.",
                final.Markdown);
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ThinkingBlock_ToggleExpandsAndCollapsesReasoning()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 420, 400);
        try
        {
            var content = string.Join("\n", Enumerable.Repeat("Reasoning content stays readable inside its disclosure.", 30));
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(),
            [
                new RowAppended(new AssistantMessageRow("a1", StrongId.NewMessageId(),
                    [new ReasoningPart(StrongId.NewPartId(), content)],
                    IsStreaming: false, At: DateTimeOffset.UtcNow)),
            ], Reset: false));
            Pump();

            var expander = Assert.Single(view.GetVisualDescendants().OfType<Expander>());
            var toggle = Assert.Single(expander.GetVisualDescendants().OfType<ToggleButton>());
            // A collapsed reasoning block keeps its disclosure but not the joined body.
            var reasoning = Assert.Single(expander.GetLogicalDescendants().OfType<SelectableTextBlock>());
            Assert.Equal(string.Empty, reasoning.Text);
            var markdown = Assert.Single(view.GetLogicalDescendants().OfType<ConversationMarkdown>());
            Assert.False(markdown.IsVisible);
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<Markdown.Avalonia.MarkdownScrollViewer>(),
                viewer => viewer.IsEffectivelyVisible);
            Assert.False(expander.IsExpanded);
            Assert.DoesNotContain(reasoning, view.GetVisualDescendants());

            var collapsedChevron = Assert.Single(toggle.GetVisualDescendants().OfType<Icon>(),
                icon => icon.Classes.Contains("thinkingCollapsed"));
            var expandedChevron = Assert.Single(toggle.GetVisualDescendants().OfType<Icon>(),
                icon => icon.Classes.Contains("thinkingExpanded"));
            Assert.True(collapsedChevron.IsEffectivelyVisible);
            Assert.False(expandedChevron.IsEffectivelyVisible);
            Assert.NotSame(collapsedChevron.Data, expandedChevron.Data);
            var thinking = Assert.Single(toggle.GetVisualDescendants().OfType<TextBlock>(), block => block.Text == "Thinking");
            foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                window.RequestedThemeVariant = variant;
                Pump();
                Assert.Equal(Assert.IsAssignableFrom<ISolidColorBrush>(view.FindResource(variant, "AlcolerTextTertiary")).Color,
                    Assert.IsAssignableFrom<ISolidColorBrush>(thinking.Foreground).Color);
            }
            await ClickAsync(window, toggle);

            Assert.True(expander.IsExpanded);
            Assert.Equal(content, reasoning.Text);
            Assert.True(reasoning.IsEffectivelyVisible);
            Assert.True(reasoning.Bounds.Height > 0);
            Assert.False(collapsedChevron.IsEffectivelyVisible);
            Assert.True(expandedChevron.IsEffectivelyVisible);
            AssertWithin(reasoning, expander);
            AssertWithin(toggle, expander);
            var reasoningScroll = Assert.Single(expander.GetVisualDescendants().OfType<ScrollViewer>());
            Assert.Equal(240, reasoningScroll.MaxHeight);
            Assert.True(reasoningScroll.Bounds.Height <= 240);
            Assert.True(reasoningScroll.Extent.Height > reasoningScroll.Viewport.Height);
            foreach (var icon in toggle.GetVisualDescendants().OfType<Icon>().Where(icon => icon.IsEffectivelyVisible))
            {
                AssertWithin(icon, toggle);
            }

            await ClickAsync(window, toggle);

            Assert.False(expander.IsExpanded);
            Assert.False(reasoning.IsEffectivelyVisible);
            Assert.True(collapsedChevron.IsEffectivelyVisible);
            Assert.False(expandedChevron.IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Disclosures_RetainManualStateAcrossStreamingResetsAndVirtualization()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 900, 800);
        try
        {
            var reasoning = new AssistantMessageRow("a1", StrongId.NewMessageId(),
                [new ReasoningPart(StrongId.NewPartId(), "Inspect the project before the next operation.")],
                false, DateTimeOffset.UtcNow);
            var tool = new ToolCallRow("t1", StrongId.NewToolCallId(), "Bash",
                JsonSerializer.SerializeToElement(new { command = "ls" }), ToolCallStatus.Succeeded,
                [new ToolResultText("file.txt")], false, TimeSpan.FromMilliseconds(420), DateTimeOffset.UtcNow);
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(),
                [new RowAppended(reasoning), new RowAppended(tool)], Reset: false));
            Pump();
            var reasoningItem = Assert.IsType<AssistantMessageItemViewModel>(viewModel.Items[0]);
            var toolItem = Assert.IsType<ToolCallItemViewModel>(viewModel.Items[1]);
            var expander = Assert.Single(view.GetVisualDescendants().OfType<Expander>());
            await ClickAsync(window, expander.GetVisualDescendants().OfType<ToggleButton>().Single());
            await ClickAsync(window, ToolHeader(view, toolItem));
            Assert.True(reasoningItem.IsReasoningExpanded);
            Assert.True(toolItem.IsExpanded);

            var updated = reasoning with
            {
                Parts = [.. reasoning.Parts, new TextPart(StrongId.NewPartId(), "Streaming commentary")],
                IsStreaming = true,
            };
            var filler = Enumerable.Range(0, 40).Select(index => (ConversationRow)new ToolCallRow($"f{index}",
                StrongId.NewToolCallId(), "Read", JsonSerializer.SerializeToElement(new { file_path = $"file{index}.txt" }),
                ToolCallStatus.Succeeded, null, false, TimeSpan.Zero, DateTimeOffset.UtcNow)).ToArray();
            viewModel.ApplyUpdate(new ProjectionUpdate(2, TestSnapshots.State(TurnPhase.Streaming), [], Reset: true,
                ResetRows: [updated, tool, .. filler]));
            Pump();
            Assert.Same(reasoningItem, viewModel.Items[0]);
            Assert.Same(toolItem, viewModel.Items[1]);
            Assert.True(reasoningItem.IsReasoningExpanded);
            Assert.True(toolItem.IsExpanded);
            await RenderAsync(window);
            view.Scroller.ScrollToEnd();
            await RenderAsync(window);
            var items = view.FindControl<ItemsControl>("TimelineItems")!;
            items.ScrollIntoView(0);
            view.Scroller.ScrollToHome();
            await RenderAsync(window);

            var restored = Assert.Single(view.GetVisualDescendants().OfType<Expander>(),
                control => ReferenceEquals(control.DataContext, reasoningItem));
            Assert.True(restored.IsExpanded);
            Assert.Contains(restored.GetVisualDescendants().OfType<SelectableTextBlock>(),
                text => text.IsEffectivelyVisible && text.Text == reasoningItem.ReasoningBlocks.Single());
            Assert.Contains(view.GetVisualDescendants().OfType<SelectableTextBlock>(),
                text => text.IsEffectivelyVisible && text.Text == "file.txt");
            AssertHeaderDuration(ToolHeader(view, toolItem), "420ms");

            await ClickAsync(window, restored.GetVisualDescendants().OfType<ToggleButton>().Single());
            await ClickAsync(window, ToolHeader(view, toolItem));
            viewModel.ApplyUpdate(new ProjectionUpdate(3, TestSnapshots.State(), [], Reset: true,
                ResetRows: [updated with { IsStreaming = false }, tool, .. filler]));
            Pump();
            Assert.False(reasoningItem.IsReasoningExpanded);
            Assert.False(toolItem.IsExpanded);
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public void ToolCallRow_RendersFileChangeCountsAndHidesZeroSides()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 900, 1000);
        try
        {
            var row = new ToolCallRow("t1", StrongId.NewToolCallId(), "Edit",
                JsonSerializer.SerializeToElement(new { file_path = "src/AgentRuntime.cs" }),
                ToolCallStatus.Succeeded, [new ToolResultText("updated")], IsError: false,
                Duration: TimeSpan.FromMilliseconds(20), StartedAt: DateTimeOffset.UtcNow,
                FileChange: new FileChangeStats(2, 5));
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(),
                [new RowAppended(row)], Reset: false));
            Pump();

            var toolItem = Assert.IsType<ToolCallItemViewModel>(Assert.Single(viewModel.Items));
            var button = ToolHeader(view, toolItem);
            var added = Assert.Single(button.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "+2");
            var removed = Assert.Single(button.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "-5");
            AssertWithin(added, button);
            AssertWithin(removed, button);

            viewModel.ApplyUpdate(new ProjectionUpdate(2, TestSnapshots.State(),
                [new RowUpserted(row with { FileChange = new FileChangeStats(0, 3) })], Reset: false));
            Pump();
            Assert.DoesNotContain(button.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "+0");
            Assert.Contains(button.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "-3");

            viewModel.ApplyUpdate(new ProjectionUpdate(3, TestSnapshots.State(),
                [new RowUpserted(row with { FileChange = new FileChangeStats(2, 0) })], Reset: false));
            Pump();
            Assert.Contains(button.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "+2");
            Assert.DoesNotContain(button.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "-0");
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task FileChangeSummaryRow_RendersChangedFilesWhenExpanded()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 900, 1000);
        try
        {
            var row = new FileChangeSummaryRow("summary",
                [
                    new FileChangeSummaryItem("src/AgentRuntime.cs", 2, 5),
                    new FileChangeSummaryItem("tests/FileTests.cs", 4, 0),
                ], 6, 5);
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(),
                [new RowAppended(row)], Reset: false));
            Pump();

            var item = Assert.IsType<FileChangeSummaryItemViewModel>(Assert.Single(viewModel.Items));
            var header = Assert.Single(view.GetVisualDescendants().OfType<Button>(),
                button => button.Classes.Contains("fileSummaryHeader") && ReferenceEquals(button.DataContext, item));
            Assert.Contains(header.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "2 files changed");
            Assert.Contains(header.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "+6");
            Assert.Contains(header.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "-5");
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "AgentRuntime.cs");

            await ClickAsync(window, header);
            Assert.True(item.IsExpanded);
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "AgentRuntime.cs");
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "src/");
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "FileTests.cs");
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "+2");
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "-5");
            var openButtons = view.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Classes.Contains("fileSummaryOpen") && !button.Classes.Contains("fileSummaryMore"))
                .ToArray();
            Assert.Equal(2, openButtons.Length);
            Assert.All(openButtons, button => Assert.Contains(button.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "Open"));
            var openWithButtons = view.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Classes.Contains("fileSummaryMore"))
                .ToArray();
            Assert.Equal(2, openWithButtons.Length);
            Assert.All(openWithButtons, button =>
            {
                Assert.True(button.IsEffectivelyVisible);
                Assert.Equal("Open with external app", Avalonia.Automation.AutomationProperties.GetName(button));
                Assert.Single(button.GetVisualDescendants().OfType<Icon>());
            });

            window.Width = 360;
            Pump();
            Assert.True(view.Scroller.Extent.Width <= view.Scroller.Viewport.Width + 1);
            Assert.Equal(0, view.Scroller.Offset.X);

            await ClickAsync(window, header);
            Assert.False(item.IsExpanded);
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "AgentRuntime.cs");
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public void ExitPlanModeRow_ExposesPlanAndOpenInSidePanelAction()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 900, 800);
        try
        {
            var row = new ToolCallRow("row-plan", StrongId.NewToolCallId(), "ExitPlanMode",
                JsonSerializer.SerializeToElement(new
                {
                    summary = "Implementation",
                    plan = "# Implementation\n\nBody",
                }),
                ToolCallStatus.Succeeded, [new ToolResultText("Plan approved.")], IsError: false,
                Duration: null, StartedAt: DateTimeOffset.UtcNow);
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(),
                [new RowAppended(row)], Reset: false));
            Pump();

            var item = Assert.IsType<ToolCallItemViewModel>(Assert.Single(viewModel.Items));
            Assert.True(item.HasPlan);
            Assert.Equal("# Implementation\n\nBody", item.PlanMarkdown);
            Assert.Equal("Implementation", item.PlanTitle);
            item.IsExpanded = true;
            Pump();

            var details = Assert.Single(view.GetVisualDescendants().OfType<Border>(),
                border => border.Classes.Contains("toolDetails") && ReferenceEquals(border.DataContext, item));
            var open = Assert.Single(details.GetVisualDescendants().OfType<Button>(),
                button => button.Name == "OpenPlanButton");
            Assert.True(open.IsEffectivelyVisible);
            Assert.Equal("Open in side panel", open.Content);
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData(ToolCallStatus.Succeeded, 1500, "1.5s")]
    [InlineData(ToolCallStatus.Failed, 1500, "1.5s")]
    [InlineData(ToolCallStatus.Failed, 420, "420ms")]
    public async Task ToolCallRow_CompletedDurationRemainsInCollapsedHeaderAcrossUpsertsAndDisclosure(
        ToolCallStatus status, int milliseconds, string duration)
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 900, 1000);
        try
        {
            var input = JsonSerializer.SerializeToElement(new { command = "ls", description = new string('x', 240) });
            var running = new ToolCallRow("t1", StrongId.NewToolCallId(), "Bash", input,
                ToolCallStatus.Running, Output: null, IsError: false, Duration: null,
                StartedAt: DateTimeOffset.UtcNow);
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(),
                [new RowAppended(running)], Reset: false));
            Pump();

            var toolItem = Assert.IsType<ToolCallItemViewModel>(Assert.Single(viewModel.Items));
            var button = ToolHeader(view, toolItem);
            Assert.Contains(button.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == toolItem.DisplayStatusText);
            Assert.DoesNotContain(button.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == duration);

            var completed = running with
            {
                Status = status,
                Output = [new ToolResultText("total 0\nfile.txt")],
                IsError = status == ToolCallStatus.Failed,
                Duration = TimeSpan.FromMilliseconds(milliseconds),
            };
            viewModel.ApplyUpdate(new ProjectionUpdate(2, TestSnapshots.State(),
                [new RowUpserted(completed)], Reset: false));
            Pump();

            Assert.Same(toolItem, Assert.Single(viewModel.Items));
            Assert.False(toolItem.IsExpanded);
            AssertHeaderDuration(button, duration);
            Assert.DoesNotContain(button.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text is "Running" or "Succeeded" or "running" or "succeeded");
            if (status == ToolCallStatus.Failed)
            {
                Assert.Contains(button.GetVisualDescendants().OfType<TextBlock>(),
                    block => block.IsEffectivelyVisible && block.Text == toolItem.DisplayStatusText);
            }
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<SelectableTextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == toolItem.InputJson);

            foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                window.RequestedThemeVariant = variant;
                foreach (var width in new[] { 900d, 360 })
                {
                    window.Width = width;
                    Pump();
                    AssertHeaderDuration(button, duration);
                    AssertWithin(button, view);
                    Assert.True(button.Bounds.Height <= 48, $"Tool header is not compact: {button.Bounds.Height}");
                    foreach (var control in button.GetVisualDescendants().OfType<Control>()
                                 .Where(control => control.IsEffectivelyVisible && control is TextBlock or Icon))
                    {
                        AssertWithin(control, button);
                    }
                    Assert.True(view.Scroller.Extent.Width <= view.Scroller.Viewport.Width);
                    Assert.Equal(0, view.Scroller.Offset.X);
                }
            }

            var updated = completed with { Output = [new ToolResultText("updated tool output")] };
            viewModel.ApplyUpdate(new ProjectionUpdate(3, TestSnapshots.State(),
                [new RowUpserted(updated)], Reset: false));
            Pump();
            Assert.Same(toolItem, Assert.Single(viewModel.Items));
            Assert.False(toolItem.IsExpanded);
            AssertHeaderDuration(ToolHeader(view, toolItem), duration);

            await ClickAsync(window, button);
            Assert.True(toolItem.IsExpanded);
            AssertHeaderDuration(button, duration);
            Assert.Contains(view.GetVisualDescendants().OfType<SelectableTextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == toolItem.InputJson);
            var output = Assert.Single(view.GetVisualDescendants().OfType<SelectableTextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "updated tool output");
            Assert.Equal(14, output.FontSize);
            Assert.Equal(20, output.LineHeight);
            Assert.Equal("JetBrains Mono", output.FontFamily.Name);

            viewModel.ApplyUpdate(new ProjectionUpdate(4, TestSnapshots.State(),
                [new RowUpserted(updated with { Output = [new ToolResultText("final tool output")] })], Reset: false));
            Pump();
            Assert.True(toolItem.IsExpanded);
            AssertHeaderDuration(button, duration);
            Assert.Contains(view.GetVisualDescendants().OfType<SelectableTextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "final tool output");

            await ClickAsync(window, button);
            Assert.False(toolItem.IsExpanded);
            AssertHeaderDuration(button, duration);
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<SelectableTextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "final tool output");
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public void ToolCallHeaders_UseFriendlyLabelsAndTypeSpecificIcons()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 900, 800);
        try
        {
            var tools = new (string Name, string Label)[]
            {
                ("Bash", "Terminal"), ("Read", "Read"), ("Edit", "Edit"), ("Write", "Write"),
                ("Glob", "Search"), ("Grep", "Search"), ("Browser", "Browser"),
                ("TodoRead", "Tasks"), ("TodoWrite", "Tasks"), ("ExitPlanMode", "Plan"),
            };
            var input = JsonSerializer.SerializeToElement(new { description = "Inspect the workspace" });
            var rows = tools.Select((tool, index) => new RowAppended(new ToolCallRow($"t{index}",
                StrongId.NewToolCallId(), tool.Name, input, ToolCallStatus.Succeeded,
                Output: null, IsError: false, Duration: TimeSpan.FromMilliseconds(1500),
                StartedAt: DateTimeOffset.UtcNow))).ToArray();
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(), rows, Reset: false));
            Pump();

            foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                window.RequestedThemeVariant = variant;
                Pump();
                foreach (var item in viewModel.Items.OfType<ToolCallItemViewModel>())
                {
                    var header = ToolHeader(view, item);
                    var texts = header.GetVisualDescendants().OfType<TextBlock>().ToArray();
                    var expectedLabel = tools.Single(tool => tool.Name == item.ToolName).Label;
                    Assert.Equal(expectedLabel, item.DisplayName);
                    var label = Assert.Single(texts, block => block.IsEffectivelyVisible && block.Text == expectedLabel);
                    Assert.False(string.IsNullOrWhiteSpace(item.DisplayName));
                    Assert.DoesNotContain('_', item.DisplayName);
                    Assert.Equal(14, label.FontSize);
                    Assert.Equal(Assert.IsAssignableFrom<ISolidColorBrush>(view.FindResource(variant, "AlcolerTextTertiary")).Color,
                        Assert.IsAssignableFrom<ISolidColorBrush>(label.Foreground).Color);
                    var summary = Assert.Single(texts, block => block.IsEffectivelyVisible && block.Text == "Inspect the workspace");
                    Assert.Equal(14, summary.FontSize);
                    Assert.Equal(TextTrimming.CharacterEllipsis, summary.TextTrimming);
                    Assert.Equal(Assert.IsAssignableFrom<ISolidColorBrush>(view.FindResource(variant, "AlcolerTextTertiary")).Color,
                        Assert.IsAssignableFrom<ISolidColorBrush>(summary.Foreground).Color);
                    Assert.DoesNotContain(texts, block => block.IsEffectivelyVisible && block.Text is "Succeeded" or "succeeded");
                    AssertHeaderDuration(header, "1.5s");
                    if (item.ToolName is "TodoRead" or "TodoWrite" or "ExitPlanMode")
                    {
                        Assert.NotEqual(item.ToolName, item.DisplayName);
                        Assert.DoesNotContain(texts, block => block.IsEffectivelyVisible && block.Text == item.ToolName);
                    }

                    var icon = header.GetVisualDescendants().OfType<Icon>().First();
                    Assert.True(icon.IsEffectivelyVisible);
                    Assert.False(string.IsNullOrWhiteSpace(item.IconPath));
                    Assert.NotNull(icon.Data);
                    Assert.Equal(Geometry.Parse(item.IconPath).ToString(), icon.Data.ToString());
                    Assert.Equal(Assert.IsAssignableFrom<ISolidColorBrush>(view.FindResource(variant, "AlcolerTextTertiary")).Color,
                        Assert.IsAssignableFrom<ISolidColorBrush>(icon.Stroke).Color);
                    AssertWithin(icon, header);
                }
            }

            var distinctTypes = viewModel.Items.OfType<ToolCallItemViewModel>()
                .Where(item => item.ToolName is not ("Glob" or "TodoWrite"))
                .Select(item => item.IconPath).ToArray();
            Assert.Equal(8, distinctTypes.Distinct().Count());
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AgentDispatch_UsesSingleLineSummaryWithoutInlineResultOrDisclosure(bool failed)
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 900, 600);
        try
        {
            var id = StrongId.NewToolCallId();
            var title = string.Join(" ", Enumerable.Repeat("Review the workspace", 12));
            var tool = new ToolCallRow("dispatch", id, "Agent",
                JsonSerializer.SerializeToElement(new { description = title, subagent_type = "Explore" }),
                ToolCallStatus.Succeeded, [new ToolResultText("# Raw child result")], false, TimeSpan.FromSeconds(60), DateTimeOffset.UtcNow);
            var state = new Alcoler.Contracts.Subagents.SubagentState(StrongId.NewSubagentId(), StrongId.NewSessionId(), title,
                failed ? Alcoler.Contracts.Subagents.SubagentStatus.Failed : Alcoler.Contracts.Subagents.SubagentStatus.Completed,
                "# Raw child result", DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow, ParentToolCallId: id, AgentType: "Explore");
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(), [], true,
                [tool, new SystemNoticeRow("agent", "subagent", "Completed - # Raw child result", state)]));
            Pump();
            var item = Assert.IsType<AgentCallItemViewModel>(Assert.Single(viewModel.Items));
            foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
                foreach (var width in new[] { 900d, 360 })
                {
                    window.RequestedThemeVariant = variant;
                    window.Width = width;
                    Pump();
                    var header = Assert.Single(view.GetVisualDescendants().OfType<Button>(), button => button.Classes.Contains("agentRow"));
                    var texts = header.GetVisualDescendants().OfType<TextBlock>().Where(block => block.IsEffectivelyVisible).ToArray();
                    Assert.Contains(texts, block => block.Text == "SubAgent");
                    var type = Assert.Single(texts, block => block.Text == "Explore");
                    Assert.Equal("JetBrains Mono", type.FontFamily.Name);
                    Assert.Equal(Assert.IsAssignableFrom<ISolidColorBrush>(view.FindResource(variant, "AlcolerAgentExplore")).Color,
                        Assert.IsAssignableFrom<ISolidColorBrush>(type.Foreground).Color);
                    Assert.Equal(failed, texts.Any(block => block.Text == "Failed"));
                    Assert.DoesNotContain(texts, block => block.Text is "Completed" or "Running" or "60.0s" || block.Text!.Contains("Raw child result"));
                    Assert.DoesNotContain(header.GetVisualDescendants().OfType<Icon>(), icon => icon.Classes.Contains("disclosure"));
                    Assert.Empty(view.GetVisualDescendants().OfType<SelectableTextBlock>());
                    Assert.InRange(header.Bounds.Height, 27, 29);
                    AssertWithin(header, view);
                    foreach (var control in header.GetVisualDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible && control is TextBlock or Icon))
                        AssertWithin(control, header);
                    Assert.True(view.Scroller.Extent.Width <= view.Scroller.Viewport.Width);
                    Assert.Equal(item.AccessibleText, Avalonia.Automation.AutomationProperties.GetName(header));
                }
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData("turn")]
    [InlineData("tool")]
    [InlineData("files")]
    [InlineData("reasoning")]
    public async Task ExplicitExpansion_FromPinnedBottomKeepsTheVisibleAnchorInsteadOfFollowingTheFinalAnswer(string kind)
    {
        EnsureFluentTheme();
        var (view, conversation, store) = CreateTimeline();
        var window = Host(view, 680, 520);
        try
        {
            var at = DateTimeOffset.UtcNow;
            List<ConversationRow> rows =
            [
                new SystemNoticeRow("prefix", "notice", string.Join("\n", Enumerable.Repeat("Earlier completed work", 40))),
                new UserMessageRow("u1", "Inspect this process", at),
            ];
            if (kind == "turn")
                rows.AddRange(Enumerable.Range(0, 18).Select(index => new ToolCallRow($"t{index}", StrongId.NewToolCallId(),
                    "Read", JsonSerializer.SerializeToElement(new { path = $"file{index}.txt" }), ToolCallStatus.Succeeded,
                    null, false, TimeSpan.FromSeconds(1), at)));
            if (kind == "tool")
                rows.Add(new ToolCallRow("t1", StrongId.NewToolCallId(), "Read", JsonSerializer.SerializeToElement(
                    Enumerable.Range(0, 80).ToDictionary(index => $"field{index}", _ => "Input detail")),
                    ToolCallStatus.Succeeded, null, false, TimeSpan.FromSeconds(1), at));
            if (kind == "files")
                rows.Add(new FileChangeSummaryRow("f1", Enumerable.Range(0, 30)
                    .Select(index => new FileChangeSummaryItem($"file{index}.txt", 1, 1)).ToArray(), 30, 30));
            List<MessagePart> parts = [new TextPart(StrongId.NewPartId(), "Final answer")];
            if (kind == "reasoning")
                parts.Insert(0, new ReasoningPart(StrongId.NewPartId(), string.Join("\n", Enumerable.Repeat("Long reasoning", 40))));
            rows.Add(new AssistantMessageRow("a1", StrongId.NewMessageId(), parts, false, at));
            conversation.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(), [], Reset: true, ResetRows: rows));
            var user = Assert.Single(conversation.Items.OfType<UserMessageItemViewModel>());
            if (kind != "turn" && user.HasTurnSummary)
                conversation.ToggleTurnSummary(user);
            await RenderAsync(window);
            var items = view.FindControl<ItemsControl>("TimelineItems")!;
            var panel = Assert.IsType<ConversationPanel>(items.ItemsPanelRoot);
            var anchor = Assert.IsType<TimelineScrollAnchor>(panel.CaptureReadingAnchor());
            Assert.InRange(view.Scroller.Extent.Height - view.Scroller.Viewport.Height - view.Scroller.Offset.Y, 0, 1);
            Assert.True(conversation.CaptureReadingState().FollowLatest);
            var button = kind switch
            {
                "turn" => Assert.Single(view.GetVisualDescendants().OfType<Button>(), control => control.Classes.Contains("turnSummaryRow")),
                "tool" => Assert.Single(view.GetVisualDescendants().OfType<Button>(), control => control.Classes.Contains("toolRow") && control.DataContext is ToolCallItemViewModel),
                "files" => Assert.Single(view.GetVisualDescendants().OfType<Button>(), control => control.Classes.Contains("fileSummaryHeader")),
                _ => Assert.Single(view.GetVisualDescendants().OfType<Button>(), control => control.Name == "ThinkingToggle"),
            };
            var before = button.TranslatePoint(default, view.Scroller)!.Value.Y;
            var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            Assert.True(new Rect(window.ClientSize).Contains(point));
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await RenderAsync(window);
            await RenderAsync(window);

            Assert.False(conversation.CaptureReadingState().FollowLatest);
            AssertRowAnchor(view, panel, anchor);
            Assert.InRange(Math.Abs(button.TranslatePoint(default, view.Scroller)!.Value.Y - before), 0, 1);
            Assert.True(view.Scroller.Extent.Height - view.Scroller.Viewport.Height - view.Scroller.Offset.Y > 200,
                DescribeTimeline(view));
            Assert.True(kind switch
            {
                "turn" => user.IsTurnExpanded,
                "tool" => Assert.Single(conversation.Items.OfType<ToolCallItemViewModel>()).IsExpanded,
                "files" => Assert.Single(conversation.Items.OfType<FileChangeSummaryItemViewModel>()).IsExpanded,
                _ => Assert.Single(conversation.Items.OfType<AssistantMessageItemViewModel>()).IsReasoningExpanded,
            });
        }
        finally
        {
            window.Close();
            conversation.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadingState_RestoresRealRowAnchorAfterFoldingAndKeepsItWhenRowsAboveGrow(bool recreateView)
    {
        EnsureFluentTheme();
        var (view, original, store) = CreateTimeline();
        var window = Host(view, 680, 320);
        using var otherStore = new ProjectionStore(() => throw new NotSupportedException(), StrongId.NewSessionId(),
            InlineUiScheduler.Instance, TestSnapshots.State());
        using var other = new ConversationViewModel(new FakeAgentRuntime(), otherStore);
        using var restoredStore = new ProjectionStore(() => throw new NotSupportedException(), StrongId.NewSessionId(),
            InlineUiScheduler.Instance, TestSnapshots.State());
        ConversationViewModel? restored = null;
        try
        {
            var at = DateTimeOffset.UtcNow;
            var rows = Enumerable.Range(0, 24).SelectMany(index => new ConversationRow[]
            {
                new UserMessageRow($"u{index}", $"Request {index}", at),
                new ToolCallRow($"t{index}", StrongId.NewToolCallId(), "Read",
                    JsonSerializer.SerializeToElement(new { file_path = $"file{index}.txt" }), ToolCallStatus.Succeeded,
                    null, false, TimeSpan.FromSeconds(1), at),
                new AssistantMessageRow($"a{index}", StrongId.NewMessageId(),
                    [new ReasoningPart(StrongId.NewPartId(), $"Reasoning {index}"),
                     new TextPart(StrongId.NewPartId(), $"Answer {index}. The reader can return to this completed turn.")], false, at),
            }).ToArray();
            original.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(), [], Reset: true, ResetRows: rows));
            var user = Assert.IsType<UserMessageItemViewModel>(original.Items[36]);
            var tool = Assert.IsType<ToolCallItemViewModel>(original.Items[37]);
            var assistant = Assert.IsType<AssistantMessageItemViewModel>(original.Items[38]);
            original.ToggleTurnSummary(user);
            tool.IsExpanded = true;
            assistant.IsReasoningExpanded = true;
            await RenderAsync(window);
            var items = view.FindControl<ItemsControl>("TimelineItems")!;
            items.ScrollIntoView(37);
            await RenderAsync(window);
            var toolContainer = Assert.Single(((ConversationPanel)items.ItemsPanelRoot!).Children,
                child => ReferenceEquals(child.DataContext, tool));
            var top = toolContainer.TranslatePoint(default, view.Scroller)!.Value.Y;
            view.Scroller.Offset = new Vector(0, view.Scroller.Offset.Y + top + 18);
            await RenderAsync(window);
            var saved = original.CaptureReadingState();
            var anchor = Assert.IsType<TimelineScrollAnchor>(saved.Anchor);
            Assert.Equal(tool.RowId, anchor.RowId);
            Assert.False(saved.FollowLatest);
            Assert.InRange(Math.Abs(anchor.RelativeOffset + 18), 0, 1);

            other.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(), [], Reset: true,
                ResetRows: Enumerable.Range(0, 30).Select(index => (ConversationRow)new UserMessageRow(
                    $"other{index}", "Other history " + new string('x', 100), at)).ToArray()));
            restored = new ConversationViewModel(new FakeAgentRuntime(), restoredStore, readingState: saved);
            restored.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(), [], Reset: true,
                ResetRows: [new SystemNoticeRow("new-prefix", "notice", "New context above the saved reading position"), .. rows]));
            original.Dispose();
            if (recreateView)
            {
                view = new TimelineView();
                window.Content = view;
            }
            view.DataContext = restored;
            view.DataContext = other;
            await RenderAsync(window);
            Assert.InRange(view.Scroller.Extent.Height - view.Scroller.Viewport.Height - view.Scroller.Offset.Y, 0, 1);
            view.DataContext = restored;
            await RenderAsync(window);
            await RenderAsync(window);

            items = view.FindControl<ItemsControl>("TimelineItems")!;
            var panel = Assert.IsType<ConversationPanel>(items.ItemsPanelRoot);
            var restoredTool = Assert.Single(restored.Items.OfType<ToolCallItemViewModel>(), item => item.RowId == tool.RowId);
            Assert.NotSame(tool, restoredTool);
            Assert.True(restoredTool.IsExpanded);
            Assert.False(restoredTool.IsFolded);
            Assert.True(Assert.Single(restored.Items.OfType<UserMessageItemViewModel>(), item => item.RowId == user.RowId).IsTurnExpanded);
            Assert.True(Assert.Single(restored.Items.OfType<AssistantMessageItemViewModel>(), item => item.RowId == assistant.RowId).IsReasoningExpanded);
            Assert.All(panel.Children, child => Assert.Contains(child.DataContext, restored.Items));
            Assert.True(panel.Children.Count < restored.Items.Count / 2, DescribeTimeline(view));
            AssertRowAnchor(view, panel, anchor);

            var before = view.Scroller.Offset.Y;
            var above = Assert.IsType<UserMessageRow>(rows[36]);
            Assert.Contains(panel.Children, child => (child.DataContext as TimelineItemViewModel)?.RowId == above.RowId);
            restored.ApplyUpdate(new ProjectionUpdate(2, TestSnapshots.State(),
                [new RowUpserted(above with { Text = string.Join("\n", Enumerable.Repeat("Earlier content grew while reading.", 24)) })], Reset: false));
            await RenderAsync(window);
            await RenderAsync(window);

            Assert.True(view.Scroller.Offset.Y > before + 200, DescribeTimeline(view));
            AssertRowAnchor(view, panel, anchor);
            Assert.False(restored.CaptureReadingState().FollowLatest);
        }
        finally
        {
            window.Close();
            original.Dispose();
            restored?.Dispose();
            store.Dispose();
        }
    }

    private static void AssertRowAnchor(TimelineView view, ConversationPanel panel, TimelineScrollAnchor anchor)
    {
        var container = Assert.Single(panel.Children,
            child => (child.DataContext as TimelineItemViewModel)?.RowId == anchor.RowId);
        var top = container.TranslatePoint(default, view.Scroller)!.Value.Y;
        Assert.InRange(Math.Abs(top - anchor.RelativeOffset), 0, 1);
    }

    [AvaloniaFact]
    public void AutoScroll_PinsToBottomOnlyWhenUserIsNearBottom()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 420, 260);
        try
        {
            var filler = Enumerable.Range(0, 30).Select(i => new RowAppended(
                new UserMessageRow($"u{i}", $"line {i} " + new string('x', 120), DateTimeOffset.UtcNow))).ToArray();
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(), filler, Reset: false));
            Pump();

            Assert.Equal(1, view.AutoScrollCount);
            var scroller = view.Scroller;
            Assert.True(scroller.Extent.Height > scroller.Viewport.Height,
                $"extent {scroller.Extent.Height} must exceed viewport {scroller.Viewport.Height}");
            Assert.True(scroller.Offset.Y > 0);

            scroller.Offset = new Vector(0, 0);
            Pump();

            viewModel.ApplyUpdate(new ProjectionUpdate(2, TestSnapshots.State(),
            [
                new RowAppended(new UserMessageRow("u30", "line 30 " + new string('x', 120), DateTimeOffset.UtcNow)),
            ], Reset: false));
            Pump();

            Assert.True(view.AutoScrollCount == 1, DescribeTimeline(view));
            Assert.Equal(0, scroller.Offset.Y);
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task JumpToLatest_AppearsWhenReadingEarlierRowsAndReturnsToFollowingLatest()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 420, 260);
        try
        {
            var filler = Enumerable.Range(0, 30).Select(i => new RowAppended(
                new UserMessageRow($"u{i}", $"line {i} " + new string('x', 120), DateTimeOffset.UtcNow))).ToArray();
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(), filler, Reset: false));
            await RenderAsync(window);

            var jump = view.FindControl<Button>("JumpToLatestButton")!;
            Assert.False(jump.IsVisible);
            var scroller = view.Scroller;
            Assert.True(scroller.Offset.Y > 0);

            scroller.Offset = new Vector(0, 0);
            await RenderAsync(window);

            Assert.True(jump.IsEffectivelyVisible);
            Assert.Contains(jump.GetVisualDescendants().OfType<TextBlock>(),
                block => block.Text == "Jump to latest");
            Assert.Equal("Jump to latest", Avalonia.Automation.AutomationProperties.GetName(jump));

            viewModel.ApplyUpdate(new ProjectionUpdate(2, TestSnapshots.State(),
                [new RowAppended(new UserMessageRow("u30", "line 30", DateTimeOffset.UtcNow))], Reset: false));
            await RenderAsync(window);
            Assert.Equal(0, scroller.Offset.Y);
            Assert.True(jump.IsVisible);

            await ClickAsync(window, jump);
            await RenderAsync(window);

            Assert.InRange(scroller.Extent.Height - scroller.Viewport.Height - scroller.Offset.Y, 0, 1);
            Assert.True(viewModel.CaptureReadingState().FollowLatest);
            Assert.False(jump.IsVisible);

            var scrollCount = view.AutoScrollCount;
            viewModel.ApplyUpdate(new ProjectionUpdate(3, TestSnapshots.State(),
                [new RowAppended(new UserMessageRow("u31", "line 31 " + new string('x', 120), DateTimeOffset.UtcNow))], Reset: false));
            await RenderAsync(window);
            Assert.Equal(scrollCount + 1, view.AutoScrollCount);
            Assert.InRange(scroller.Extent.Height - scroller.Viewport.Height - scroller.Offset.Y, 0, 1);
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task JumpToLatest_TracksConversationCenterWhenStatusPanelReservesSpace()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 900, 260);
        try
        {
            var filler = Enumerable.Range(0, 30).Select(i => new RowAppended(
                new UserMessageRow($"u{i}", $"line {i} " + new string('x', 120), DateTimeOffset.UtcNow))).ToArray();
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(), filler, Reset: false));
            await RenderAsync(window);
            view.Scroller.Offset = new Vector(0, 0);
            await RenderAsync(window);

            var jump = view.FindControl<Button>("JumpToLatestButton")!;
            var anchor = view.FindControl<ConversationLayout>("JumpToLatestAnchor")!;
            Assert.True(jump.IsEffectivelyVisible);
            Assert.InRange(Center(jump), view.Bounds.Width / 2 - 1, view.Bounds.Width / 2 + 1);

            ConversationLayout.SetReserveStatusPanelSpace(view, true);
            await RenderAsync(window);

            var shift = Assert.IsType<TranslateTransform>(anchor.RenderTransform).X;
            Assert.InRange(shift, -168.5, -167.5);
            Assert.InRange(Center(jump), view.Bounds.Width / 2 - 169, view.Bounds.Width / 2 - 167);
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }

        double Center(Control control) =>
            control.TranslatePoint(new Point(control.Bounds.Width / 2, 0), view)!.Value.X;
    }

    [AvaloniaFact]
    public async Task AutoScroll_StreamingUpsertDoesNotMoveReaderAwayFromEarlierMessages()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 420, 260);
        try
        {
            var initial = string.Join("\n\n", Enumerable.Range(0, 15).Select(index =>
                $"Earlier response paragraph {index}. The reader can review this content while the assistant continues streaming."));
            var assistant = new AssistantMessageRow("a1", StrongId.NewMessageId(),
                [new TextPart(StrongId.NewPartId(), initial)], true, DateTimeOffset.UtcNow);
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(),
            [
                new RowAppended(new UserMessageRow("u1", "Explain how the conversation renderer handles streaming.", DateTimeOffset.UtcNow)),
                new RowAppended(assistant),
            ], Reset: false));
            Pump();
            var scroller = view.Scroller;
            Assert.True(scroller.Extent.Height > scroller.Viewport.Height);
            Assert.True(scroller.Offset.Y > 0);

            var items = view.FindControl<ItemsControl>("TimelineItems")!;
            items.ScrollIntoView(viewModel.Items.Count - 1);
            await RenderAsync(window);
            Assert.NotEmpty(view.GetVisualDescendants().OfType<ConversationMarkdownFragment>());
            var earlier = Assert.Single(view.GetVisualDescendants().OfType<ColorTextBlock.Avalonia.CTextBlock>(),
                block => block.Text.StartsWith("Earlier response paragraph 5.", StringComparison.Ordinal));
            var paragraphPosition = earlier.TranslatePoint(default, scroller);
            Assert.True(paragraphPosition.HasValue, DescribeTimeline(view));
            var target = scroller.Offset.Y + paragraphPosition.Value.Y - 24;
            Assert.True(target > 0, DescribeTimeline(view));
            scroller.Offset = new Vector(0, target);
            await RenderAsync(window);
            var readingOffset = scroller.Offset;
            var previousExtent = scroller.Extent.Height;
            var scrollCount = view.AutoScrollCount;
            Assert.True(previousExtent - scroller.Viewport.Height - readingOffset.Y > 80, DescribeTimeline(view));
            var earlierText = earlier.Text;
            var anchor = Assert.Single(view.GetVisualDescendants().OfType<ColorTextBlock.Avalonia.CTextBlock>(),
                block => block.Text == earlierText);
            var earlierOrigin = anchor.TranslatePoint(default, scroller)!.Value;
            Assert.True(earlierOrigin.Y >= 0 && earlierOrigin.Y < scroller.Viewport.Height,
                $"Reading paragraph is not in the viewport: y {earlierOrigin.Y}; {DescribeTimeline(view)}");

            var expanded = initial + "\n\n" + string.Join("\n\n", Enumerable.Repeat(
                "The assistant keeps streaming while the reader examines earlier content.", 30));
            var updated = assistant with { Parts = [new TextPart(StrongId.NewPartId(), expanded)] };
            viewModel.ApplyUpdate(new ProjectionUpdate(2, TestSnapshots.State(),
                [new RowUpserted(updated)], Reset: false));
            var retained = await WaitForParagraphAsync(window, view, earlierText);

            Assert.True(scroller.Extent.Height > previousExtent,
                $"Realized streaming answer did not grow: before {previousExtent}, after {scroller.Extent.Height}");
            Assert.Equal(readingOffset, scroller.Offset);
            Assert.Equal(expanded, StreamingText(view));
            Assert.Equal(earlierOrigin, retained.TranslatePoint(default, scroller)!.Value);
            Assert.Equal(scrollCount, view.AutoScrollCount);

            viewModel.ApplyUpdate(new ProjectionUpdate(3, TestSnapshots.State(),
                [new RowUpserted(updated with { IsStreaming = false })], Reset: false));
            var completed = await WaitForParagraphAsync(window, view, earlierText);
            Assert.Equal(readingOffset, scroller.Offset);
            Assert.Equal(earlierOrigin, completed.TranslatePoint(default, scroller)!.Value);
            Assert.Equal(scrollCount, view.AutoScrollCount);
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScrollExtent_MixedToolHistoryRetainsMeasuredAnswerHeightWhileReadingEarlierRows(bool streaming)
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 900, 600);
        try
        {
            var tools = Enumerable.Range(0, 100).Select(index => (ConversationRow)new ToolCallRow($"t{index}",
                StrongId.NewToolCallId(), "Read", JsonSerializer.SerializeToElement(new { file_path = $"file{index}.txt" }),
                ToolCallStatus.Succeeded, null, false, TimeSpan.FromMilliseconds(3), DateTimeOffset.UtcNow)).ToArray();
            var text = string.Join("\n\n", Enumerable.Range(0, 60).Select(index =>
                $"Long answer paragraph {index}. The **measured height** with `inline code` must remain known while reading earlier operations."));
            var assistant = new AssistantMessageRow("a1", StrongId.NewMessageId(),
                [new TextPart(StrongId.NewPartId(), text)], streaming, DateTimeOffset.UtcNow);
            var state = streaming ? TestSnapshots.State(TurnPhase.Streaming) : TestSnapshots.State();
            viewModel.ApplyUpdate(new ProjectionUpdate(1, state, [], Reset: true,
                ResetRows: [.. tools, assistant]));
            var items = view.FindControl<ItemsControl>("TimelineItems")!;
            items.ScrollIntoView(viewModel.Items.Count - 1);
            await RenderAsync(window);
            view.Scroller.ScrollToEnd();
            await RenderAsync(window);
            var measuredExtent = view.Scroller.Extent.Height;
            Assert.True(measuredExtent > 4000);
            view.Scroller.ScrollToHome();
            await RenderAsync(window);
            Assert.InRange(view.Scroller.Extent.Height, measuredExtent - 64, measuredExtent + 64);
            var tail = Assert.IsAssignableFrom<Control>(items.ContainerFromIndex(viewModel.Items.Count - 1));
            Assert.True(tail.TranslatePoint(default, view.Scroller)!.Value.Y > view.Scroller.Viewport.Height);
            var offset = view.Scroller.Offset;
            viewModel.ApplyUpdate(new ProjectionUpdate(2, state,
                [new RowUpserted(assistant with { Parts = [new TextPart(StrongId.NewPartId(), text + "\n\n" + text)] })], Reset: false));
            await RenderAsync(window);
            Assert.True(view.Scroller.Extent.Height > measuredExtent + 1000);
            Assert.Equal(offset, view.Scroller.Offset);
            Assert.Equal(streaming ? 119 : 120,
                tail.GetVisualDescendants().OfType<ColorTextBlock.Avalonia.CTextBlock>()
                    .Count(block => block.Text.StartsWith("Long answer paragraph", StringComparison.Ordinal)));
            if (streaming)
            {
                Assert.Equal(text + "\n\n" + text, StreamingText(view));
                var unsealed = Assert.Single(tail.GetVisualDescendants().OfType<SelectableTextBlock>(),
                    block => block.Classes.Contains("streamingTail") && block.IsVisible);
                Assert.StartsWith("Long answer paragraph 59.", unsealed.Text, StringComparison.Ordinal);
            }
            var expandedExtent = view.Scroller.Extent;
            var offscreenTool = (ToolCallRow)tools[70];
            viewModel.ApplyUpdate(new ProjectionUpdate(3, state,
                [new RowUpserted(offscreenTool with { Duration = TimeSpan.FromSeconds(5) })], Reset: false));
            await RenderAsync(window);
            Assert.Equal(expandedExtent, view.Scroller.Extent);
            Assert.Equal(offset, view.Scroller.Offset);
            Assert.True(view.GetVisualDescendants().OfType<Button>().Count(button => button.Classes.Contains("toolRow")) < tools.Length,
                DescribeTimeline(view));
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public void ConversationPanel_AttachedAddsGrowOffsetsWithoutPerRowArrayCopies()
    {
        EnsureFluentTheme();
        var source = new ObservableCollection<object>(Enumerable.Range(0, 10_000).Select(_ => new object()));
        var (items, panel, _, window) = HostPanel(source, new FuncDataTemplate<object>((_, _) => new Border { Height = 20 }));
        try
        {
            var additions = Enumerable.Range(0, 1000).Select(_ => new object()).ToArray();
            var before = GC.GetAllocatedBytesForCurrentThread();
            foreach (var addition in additions)
                source.Add(addition);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            output.WriteLine($"10,000 attached rows plus 1,000 additions: {allocated:N0} bytes allocated.");
            Assert.True(allocated < 8_000_000, $"Attached additions allocated {allocated:N0} bytes.");
            var offsets = PanelOffsets(panel);
            Assert.InRange(offsets.Length, source.Count + 1, (source.Count + 1) * 2);
            Pump();
            items.ScrollIntoView(source.Count - 1);
            Pump();
            Assert.Equal(offsets[source.Count], panel.DesiredSize.Height, precision: 5);
            for (var index = 0; index < additions.Length; index++)
                source.RemoveAt(source.Count - 1);
            Pump();
            Assert.Same(offsets, PanelOffsets(panel));
            Assert.Equal(offsets[source.Count], panel.DesiredSize.Height, precision: 5);
            source.Clear();
            Pump();
            Assert.Same(offsets, PanelOffsets(panel));
            Assert.Equal(0, panel.DesiredSize.Height);
            Assert.Empty(panel.Children);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(-1, 40)]
    [InlineData(1, 40)]
    [InlineData(-1, 2)]
    public async Task WheelAtScrollBoundary_PreservesVisibleContentAndExtent(int direction, int rowCount)
    {
        EnsureFluentTheme();
        var (view, conversation, store) = CreateTimeline();
        var window = Host(view, 680, 320);
        try
        {
            var at = DateTimeOffset.UtcNow;
            conversation.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(), [], Reset: true, ResetRows:
                Enumerable.Range(0, rowCount).Select(index => (ConversationRow)new AssistantMessageRow($"a{index}", StrongId.NewMessageId(),
                    [new TextPart(StrongId.NewPartId(), $"Answer {index} with a markdown body.")], false, at)).ToArray()));
            await RenderAsync(window);
            var panel = Assert.Single(view.GetVisualDescendants().OfType<ConversationPanel>());
            panel.DeferIdleInterval = TimeSpan.FromSeconds(30);
            if (direction > 0)
            {
                view.Scroller.Offset = default;
                await RenderAsync(window);
            }
            var offset = view.Scroller.Offset;
            var extent = view.Scroller.Extent;
            var markdowns = view.GetVisualDescendants().OfType<ConversationMarkdown>()
                .Where(markdown => markdown.IsEffectivelyVisible).ToArray();
            Assert.True(markdowns.Length > 1);
            var point = view.Scroller.TranslatePoint(new Point(200, 100), window)!.Value;
            window.MouseMove(point);
            for (var index = 0; index < 8; index++)
            {
                window.MouseWheel(point, new Vector(0, direction));
                await RenderAsync(window);
                Assert.All(conversation.Items, row => Assert.False(row.IsContentDeferred));
                Assert.All(markdowns, markdown => Assert.True(markdown.IsEffectivelyVisible));
                Assert.Equal(offset, view.Scroller.Offset);
                Assert.Equal(extent, view.Scroller.Extent);
            }
        }
        finally
        {
            window.Close();
            conversation.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FastScroll_PreservesRealizedContentAndPromotesNewRowsOnIdleOrBoundary(bool reachBoundary)
    {
        EnsureFluentTheme();
        var (view, conversation, store) = CreateTimeline();
        var window = Host(view, 680, 320);
        try
        {
            var at = DateTimeOffset.UtcNow;
            conversation.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(), [], Reset: true, ResetRows:
                Enumerable.Range(0, 120).Select(index => (ConversationRow)new AssistantMessageRow($"a{index}", StrongId.NewMessageId(),
                    [new TextPart(StrongId.NewPartId(), $"Answer {index} with a markdown body.")], false, at)).ToArray()));
            await RenderAsync(window);
            var panel = Assert.Single(view.GetVisualDescendants().OfType<ConversationPanel>());
            panel.DeferIdleInterval = TimeSpan.FromSeconds(30);
            view.Scroller.Offset = new Vector(0, 1600);
            await RenderAsync(window);
            view.Scroller.Offset = new Vector(0, 450);
            await RenderAsync(window);
            Assert.All(conversation.Items, row => Assert.False(row.IsContentDeferred));
            var measuredHeights = new Dictionary<object, double>(PanelHeights(panel), ReferenceEqualityComparer.Instance);
            var realized = panel.Children.Select(child => Assert.IsType<AssistantMessageItemViewModel>(child.DataContext)).ToArray();
            var point = view.Scroller.TranslatePoint(new Point(200, 100), window)!.Value;
            window.MouseMove(point);
            for (var index = 0; index < 3; index++)
                window.MouseWheel(point, new Vector(0, -0.25));
            await RenderAsync(window);
            Assert.All(realized, row => Assert.False(row.IsContentDeferred));

            window.MouseWheel(point, new Vector(0, -15));
            await RenderAsync(window);
            Assert.True(view.Scroller.Offset.Y > 450);
            var deferred = conversation.Items.OfType<AssistantMessageItemViewModel>()
                .First(row => row.IsContentDeferred && row.ShowFinalMarkdown is false);
            Assert.DoesNotContain(deferred, realized);
            var deferredMarkdown = Assert.Single(view.GetVisualDescendants().OfType<ConversationMarkdown>(),
                markdown => ReferenceEquals(markdown.DataContext, deferred));
            Assert.False(deferredMarkdown.IsVisible);

            var cachedDeferred = conversation.Items.Where(row => row.IsContentDeferred && measuredHeights.ContainsKey(row)).ToArray();
            Assert.NotEmpty(cachedDeferred);
            foreach (var row in cachedDeferred)
            {
                Assert.Equal(measuredHeights[row], PanelHeights(panel)[row]);
                var index = conversation.Items.IndexOf(row);
                Assert.Equal(measuredHeights[row], PanelOffsets(panel)[index + 1] - PanelOffsets(panel)[index], precision: 5);
            }

            if (reachBoundary)
            {
                window.MouseWheel(point, new Vector(0, -1000));
                await RenderAsync(window);
                Assert.InRange(view.Scroller.Extent.Height - view.Scroller.Viewport.Height - view.Scroller.Offset.Y, 0, 1);
            }
            else
            {
                panel.DeferIdleInterval = TimeSpan.FromMilliseconds(20);
                window.MouseWheel(point, new Vector(0, -0.25));
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
                while (conversation.Items.Any(row => row.IsContentDeferred))
                {
                    await Task.Delay(10);
                    await RenderAsync(window);
                    Assert.True(DateTime.UtcNow < deadline, "Deferred content did not recover after wheel input stopped.");
                }
                Assert.All(view.GetVisualDescendants().OfType<ConversationMarkdown>(),
                    markdown => Assert.True(markdown.IsVisible));
            }
            Assert.All(conversation.Items, row => Assert.False(row.IsContentDeferred));
            Assert.True(deferred.ShowFinalMarkdown);
        }
        finally
        {
            window.Close();
            conversation.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FastScroll_PromotionPreservesReadingPositionUnlessExplicitlyJumping(bool jumpToRow)
    {
        EnsureFluentTheme();
        var (view, conversation, store) = CreateTimeline();
        var window = Host(view, 680, 320);
        try
        {
            var at = DateTimeOffset.UtcNow;
            var text = string.Join("\n\n", Enumerable.Range(0, 30).Select(index =>
                $"Long answer paragraph {index}. Restoring this body must not displace the row being read."));
            conversation.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(), [], Reset: true, ResetRows:
                Enumerable.Range(0, 120).Select(index => index % 2 == 0
                    ? (ConversationRow)new AssistantMessageRow($"a{index}", StrongId.NewMessageId(),
                        [new TextPart(StrongId.NewPartId(), text)], false, at)
                    : new UserMessageRow($"u{index}", $"User message {index}.", at)).ToArray()));
            await RenderAsync(window);
            var items = view.FindControl<ItemsControl>("TimelineItems")!;
            var panel = Assert.Single(view.GetVisualDescendants().OfType<ConversationPanel>());
            panel.DeferIdleInterval = TimeSpan.FromSeconds(30);
            Assert.True(PanelHeights(panel).ContainsKey(conversation.Items[0]));
            var above = conversation.Items[60];
            Assert.False(PanelHeights(panel).ContainsKey(above));
            var point = view.Scroller.TranslatePoint(new Point(200, 100), window)!.Value;
            window.MouseMove(point);
            for (var index = 0; index < 3; index++)
                window.MouseWheel(point, new Vector(0, 0.25));
            await RenderAsync(window);

            view.Scroller.Offset = new Vector(0, PanelOffsets(panel)[61]);
            await RenderAsync(window);
            var target = Assert.IsAssignableFrom<Control>(items.ContainerFromIndex(61));
            var top = target.TranslatePoint(default, view.Scroller)!.Value.Y;
            view.Scroller.Offset = new Vector(0, view.Scroller.Offset.Y + top + 30);
            await RenderAsync(window);
            var anchor = Assert.IsType<TimelineScrollAnchor>(panel.CaptureReadingAnchor());
            Assert.Equal("u61", anchor.RowId);
            Assert.True(above.IsContentDeferred);
            var estimatedHeight = PanelHeights(panel)[above];
            Assert.True(estimatedHeight < 100);
            var offset = view.Scroller.Offset.Y;
            var promotions = 0;
            panel.DeferredContentPromoting += (_, _) => promotions++;

            if (jumpToRow)
                items.ScrollIntoView(0);
            else
                panel.PromoteRealizedContent();
            await RenderAsync(window);

            Assert.True(PanelHeights(panel)[above] > estimatedHeight + 1000);
            if (jumpToRow)
            {
                var jumped = Assert.IsAssignableFrom<Control>(items.ContainerFromIndex(0));
                var origin = jumped.TranslatePoint(default, view.Scroller)!.Value;
                Assert.True(new Rect(origin, jumped.Bounds.Size).Intersects(new Rect(view.Scroller.Viewport)), DescribeTimeline(view));
                Assert.NotEqual(anchor.RowId, panel.CaptureReadingAnchor()?.RowId);
                Assert.Equal(0, promotions);
            }
            else
            {
                Assert.Equal(1, promotions);
                AssertRowAnchor(view, panel, anchor);
                Assert.True(view.Scroller.Offset.Y > offset + 1000, DescribeTimeline(view));
            }
            Assert.All(conversation.Items, row => Assert.False(row.IsContentDeferred));
            Assert.False(conversation.CaptureReadingState().FollowLatest);
        }
        finally
        {
            window.Close();
            conversation.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task FastScroll_MeasuresTallUserMessagesWithoutDeferringTheirVisibleContent()
    {
        EnsureFluentTheme();
        var (view, conversation, store) = CreateTimeline();
        var window = Host(view, 680, 320);
        try
        {
            var at = DateTimeOffset.UtcNow;
            var text = string.Join("\n\n", Enumerable.Repeat("A multiline user message must retain its full height while scrolling.", 6));
            conversation.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(), [], Reset: true, ResetRows:
                Enumerable.Range(0, 120).Select(index => index % 2 == 0
                    ? (ConversationRow)new UserMessageRow($"u{index}", text, at)
                    : new AssistantMessageRow($"a{index}", StrongId.NewMessageId(),
                        [new TextPart(StrongId.NewPartId(), $"Answer {index} with a markdown body.")], false, at)).ToArray()));
            await RenderAsync(window);
            var panel = Assert.Single(view.GetVisualDescendants().OfType<ConversationPanel>());
            panel.DeferIdleInterval = TimeSpan.FromSeconds(30);
            view.Scroller.Offset = new Vector(0, 450);
            await RenderAsync(window);
            var point = view.Scroller.TranslatePoint(new Point(200, 100), window)!.Value;
            window.MouseMove(point);
            for (var index = 0; index < 3; index++)
                window.MouseWheel(point, new Vector(0, -0.25));
            await RenderAsync(window);
            window.MouseWheel(point, new Vector(0, -15));
            await RenderAsync(window);
            Assert.Contains(conversation.Items, row => row.IsContentDeferred);
            var userContainers = panel.Children.Where(child => child.DataContext is UserMessageItemViewModel).ToArray();
            Assert.NotEmpty(userContainers);
            foreach (var container in userContainers)
            {
                var row = Assert.IsType<UserMessageItemViewModel>(container.DataContext);
                Assert.False(row.IsContentDeferred);
                Assert.True(container.DesiredSize.Height > 48);
                var index = conversation.Items.IndexOf(row);
                Assert.Equal(container.DesiredSize.Height, PanelOffsets(panel)[index + 1] - PanelOffsets(panel)[index], precision: 5);
            }
        }
        finally
        {
            window.Close();
            conversation.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ReleasedContainers_ArePooledAndReusedWhenScrolledBack()
    {
        EnsureFluentTheme();
        var (view, conversation, store) = CreateTimeline();
        var window = Host(view, 680, 320);
        try
        {
            var at = DateTimeOffset.UtcNow;
            conversation.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(), [], Reset: true, ResetRows:
                Enumerable.Range(0, 60).Select(index => (ConversationRow)new ToolCallRow($"t{index}", StrongId.NewToolCallId(), "Read",
                    JsonSerializer.SerializeToElement(new { file_path = $"file{index}.txt" }), ToolCallStatus.Succeeded,
                    null, false, TimeSpan.FromSeconds(1), at)).ToArray()));
            await RenderAsync(window);
            var items = view.FindControl<ItemsControl>("TimelineItems")!;
            var panel = Assert.Single(view.GetVisualDescendants().OfType<ConversationPanel>());
            panel.DeferIdleInterval = TimeSpan.FromSeconds(30);
            // The fresh conversation follows the latest row; return to the top
            // so row 0 is realized before its container is captured.
            view.Scroller.Offset = default;
            await RenderAsync(window);
            var first = items.ContainerFromIndex(0);
            Assert.NotNull(first);

            view.Scroller.Offset = new Vector(0, 1200);
            await RenderAsync(window);
            Assert.Null(items.ContainerFromIndex(0));

            view.Scroller.Offset = default;
            await RenderAsync(window);
            Assert.Same(first, items.ContainerFromIndex(0));
            var header = Assert.Single(view.GetVisualDescendants().OfType<Button>(),
                button => button.Classes.Contains("toolRow") && ReferenceEquals(button.DataContext, conversation.Items[0]));
            Assert.True(header.IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
            conversation.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public void ConversationPanel_SpareOffsetCapacityPreservesFocusAndScrollIntoViewAcrossChanges()
    {
        EnsureFluentTheme();
        var source = new ObservableCollection<Control>(Enumerable.Range(0, 48)
            .Select(index => (Control)new Button { Height = 40, Content = $"Row {index}" }));
        var (items, panel, scroll, window) = HostPanel(source);
        try
        {
            for (var index = 0; index < source.Count; index++)
                items.ScrollIntoView(index);
            TracePanelHeights("After measuring every row", panel, source);
            scroll.ScrollToHome();
            Pump();
            TracePanelHeights("After returning home", panel, source);
            Assert.Equal(source.Count, PanelHeights(panel).Count);
            Assert.All(PanelHeights(panel).Values, height => Assert.Equal(40, height));
            var focused = source[5];
            Assert.True(focused.Focus());
            scroll.Offset = new Vector(0, 600);
            Pump();
            TracePanelHeights("After focus and scroll", panel, source);
            Assert.True(focused.IsKeyboardFocusWithin);
            source.Insert(1, new Button { Height = 40, Content = "Inserted" });
            source.RemoveAt(3);
            source.Move(30, 10);
            Pump();
            items.ScrollIntoView(1);
            Pump();
            TracePanelHeights("After mixed changes", panel, source);

            Assert.Same(focused, items.ContainerFromIndex(source.IndexOf(focused)));
            Assert.True(focused.IsKeyboardFocusWithin);
            Assert.Equal(source.IndexOf(focused), items.IndexFromContainer(focused));
            Assert.Equal(source.Count * 40, panel.DesiredSize.Height, precision: 5);
            Assert.True(PanelOffsets(panel).Length > source.Count + 1);
            items.ScrollIntoView(source.Count - 1);
            Pump();
            Assert.NotNull(items.ContainerFromIndex(source.Count - 1));
            Assert.True(focused.IsKeyboardFocusWithin);
            Assert.InRange(scroll.Offset.Y, 0, scroll.Extent.Height - scroll.Viewport.Height);
            var rowIndices = panel.Children.Where(control => control.IsVisible).Select(items.IndexFromContainer).ToArray();
            Assert.Equal(rowIndices.Order(), rowIndices);
            source[^1].Height = 80;
            Pump();
            Assert.Equal(80, PanelHeights(panel)[source[^1]]);
            Assert.Equal(source.Count * 40 + 40, panel.DesiredSize.Height, precision: 5);
            Assert.True(focused.IsKeyboardFocusWithin);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConversationPanel_SourceClearReleasesMarkdownAndImageRowsWhilePanelStaysAlive(bool replacePanel)
    {
        EnsureFluentTheme();
        var source = new ObservableCollection<object>();
        var (items, panel, _, window) = HostPanel(source, new FuncDataTemplate<object>((_, _) => new Border { Height = 20 }));
        try
        {
            var references = AddCollectiblePanelRows(source, items);
            if (replacePanel)
            {
                items.ItemsPanel = new FuncTemplate<Panel?>(() => new ConversationPanel());
                Pump();
            }
            source.Clear();
            Pump();
            Assert.Empty(panel.Children);
            AssertPresentersAwaitRemovalFrame(references, items, panel, window, requireDirectDirtyRoot: !replacePanel);
            // Detached visuals remain renderer-owned until the removal frame commits.
            await RenderAsync(window);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            Assert.All(references, reference => Assert.False(reference.IsAlive));
            GC.KeepAlive(panel);
            GC.KeepAlive(items);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void AssistantAppendText_UpdatesHasTextStyleAndAuthoritativeFinalVisibility()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 900, 800);
        try
        {
            var row = new AssistantMessageRow("a1", StrongId.NewMessageId(),
                [new TextPart(StrongId.NewPartId(), string.Empty)], true, DateTimeOffset.UtcNow);
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(TurnPhase.Streaming),
                [new RowAppended(row)], false));
            Pump();
            var assistant = Assert.Single(view.GetVisualDescendants().OfType<StackPanel>(),
                panel => panel.Classes.Contains("assistantRow"));
            Assert.DoesNotContain("hasText", assistant.Classes);

            viewModel.ApplyUpdate(new ProjectionUpdate(2, TestSnapshots.State(TurnPhase.Streaming),
                [new RowTextAppended(row.RowId, "Live text", row.At.AddSeconds(1))], false));
            Pump();
            Assert.Contains("hasText", assistant.Classes);
            Assert.Contains(assistant.GetVisualDescendants().OfType<SelectableTextBlock>(),
                text => text.IsEffectivelyVisible && text.Text == "Live text");
            viewModel.ApplyUpdate(new ProjectionUpdate(3, TestSnapshots.State(),
                [new RowUpserted(row with
                {
                    Parts = [new TextPart(StrongId.NewPartId(), "Corrected final text")],
                    IsStreaming = false,
                })], false));
            Pump();
            Assert.Contains("hasText", assistant.Classes);
            Assert.Equal("Corrected final text", Assert.Single(assistant.GetVisualDescendants().OfType<ConversationMarkdown>()).Markdown);
            viewModel.ApplyUpdate(new ProjectionUpdate(4, TestSnapshots.State(),
                [new RowUpserted(row with { IsStreaming = false })], false));
            Pump();
            Assert.DoesNotContain("hasText", assistant.Classes);
            Assert.False(Assert.IsType<AssistantMessageItemViewModel>(Assert.Single(viewModel.Items)).HasFinalMarkdown);
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference[] AddCollectiblePanelRows(ObservableCollection<object> source, ItemsControl items)
    {
        var markdown = new AssistantMessageItemViewModel("markdown", StrongId.NewMessageId());
        markdown.UpdateFrom(new AssistantMessageRow(markdown.RowId, markdown.Id,
            [new TextPart(StrongId.NewPartId(), new string('x', 100_000))], false, DateTimeOffset.UtcNow));
        var image = new FilePart(StrongId.NewPartId(), "artifact://collectible-image", "image/png");
        var user = new UserMessageItemViewModel("image", "Image", [image]);
        source.Add(markdown);
        source.Add(user);
        Pump();
        return [new WeakReference(markdown), new WeakReference(user), new WeakReference(image),
            new WeakReference(items.ContainerFromIndex(0)!), new WeakReference(items.ContainerFromIndex(1)!)];
    }

    private (ItemsControl Items, ConversationPanel Panel, ScrollViewer Scroll, Window Window) HostPanel(
        System.Collections.IEnumerable source, IDataTemplate? template = null)
    {
        var items = new ItemsControl
        {
            ItemsSource = source,
            ItemsPanel = new FuncTemplate<Panel?>(() => new ConversationPanel()),
            ItemTemplate = template,
        };
        var scroll = new ScrollViewer { Content = items, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        _window = new Window { Width = 900, Height = 320, Content = scroll };
        _window.Show();
        Pump();
        return (items, Assert.Single(items.GetVisualDescendants().OfType<ConversationPanel>()), scroll, _window);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AssertPresentersAwaitRemovalFrame(WeakReference[] references, ItemsControl items, ConversationPanel panel, Window window,
        bool requireDirectDirtyRoot)
    {
        var renderer = ((Avalonia.Rendering.IRenderRoot)window).Renderer;
        var dirty = (IEnumerable<Visual>)renderer.GetType()
            .GetField("_dirty", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(renderer)!;
        foreach (var reference in references.Skip(3))
        {
            var presenter = Assert.IsType<ContentPresenter>(reference.Target);
            Assert.Null(presenter.Content);
            Assert.Null(presenter.ContentTemplate);
            Assert.Null(presenter.DataContext);
            Assert.Null(presenter.GetVisualParent());
            Assert.Null(presenter.Parent);
            Assert.DoesNotContain(presenter, panel.Children);
            Assert.DoesNotContain(presenter, items.GetLogicalChildren());
            if (requireDirectDirtyRoot)
                Assert.Contains(presenter, dirty);
        }
    }

    private void TracePanelHeights(string stage, ConversationPanel panel, IReadOnlyList<Control> source)
    {
        var heights = PanelHeights(panel);
        var width = typeof(ConversationPanel)
            .GetField("_width", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(panel);
        var rows = source.Select((row, index) => $"{index}:{(heights.TryGetValue(row, out var height) ? height.ToString() : "estimated48")}");
        output.WriteLine($"{stage}: width={width}, extent={panel.DesiredSize.Height}, endpoint={PanelOffsets(panel)[source.Count]}, cached={heights.Count}/{source.Count}, rows=[{string.Join(", ", rows)}]");
    }

    private static Dictionary<object, double> PanelHeights(ConversationPanel panel) => (Dictionary<object, double>)typeof(ConversationPanel)
        .GetField("_heights", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(panel)!;

    private static double[] PanelOffsets(ConversationPanel panel) => (double[])typeof(ConversationPanel)
        .GetField("_offsets", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(panel)!;

    [AvaloniaFact]
    public async Task ConversationPanel_PreloadedItemsKeepStreamingHeightAndReleaseReplacedPanel()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var tools = Enumerable.Range(0, 100).Select(index => (ConversationRow)new ToolCallRow($"t{index}",
            StrongId.NewToolCallId(), "Read", JsonSerializer.SerializeToElement(new { file_path = $"file{index}.txt" }),
            ToolCallStatus.Succeeded, null, false, TimeSpan.FromMilliseconds(3), DateTimeOffset.UtcNow)).ToArray();
        var text = string.Join("\n\n", Enumerable.Repeat("Preloaded streaming answer remains measured outside the viewport.", 60));
        var assistant = new AssistantMessageRow("a1", StrongId.NewMessageId(),
            [new TextPart(StrongId.NewPartId(), text)], true, DateTimeOffset.UtcNow);
        viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(TurnPhase.Streaming), [], Reset: true,
            ResetRows: [.. tools, assistant]));
        var window = Host(view, 900, 600);
        try
        {
            var items = view.FindControl<ItemsControl>("TimelineItems")!;
            var panel = Assert.Single(view.GetVisualDescendants().OfType<ConversationPanel>());
            items.ScrollIntoView(viewModel.Items.Count - 1);
            await RenderAsync(window);
            view.Scroller.ScrollToHome();
            await RenderAsync(window);
            var extent = view.Scroller.Extent.Height;
            viewModel.ApplyUpdate(new ProjectionUpdate(2, TestSnapshots.State(TurnPhase.Streaming),
                [new RowUpserted(assistant with { Parts = [new TextPart(StrongId.NewPartId(), text + "\n\n" + text)] })], Reset: false));
            await RenderAsync(window);
            Assert.True(view.Scroller.Extent.Height > extent + 1000);
            Assert.Equal(0, view.Scroller.Offset.Y);
            var rowIndices = panel.Children.Select(child => viewModel.Items.IndexOf((TimelineItemViewModel)child.DataContext!)).ToArray();
            Assert.Equal(rowIndices.Order(), rowIndices);
            var oldContainers = panel.Children.ToArray();
            items.ItemsPanel = new FuncTemplate<Panel?>(() => new ConversationPanel());
            await RenderAsync(window);
            var replacement = Assert.Single(view.GetVisualDescendants().OfType<ConversationPanel>());
            Assert.NotSame(panel, replacement);
            Assert.Empty(panel.Children);
            foreach (var container in oldContainers)
                Assert.DoesNotContain(container, items.GetLogicalChildren());
            Assert.NotEmpty(replacement.Children);
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData("insert-start", false)]
    [InlineData("insert-middle", false)]
    [InlineData("remove-start", false)]
    [InlineData("remove-middle", false)]
    [InlineData("replace", false)]
    [InlineData("move-forward", false)]
    [InlineData("move-backward", false)]
    [InlineData("insert-start", true)]
    [InlineData("insert-middle", true)]
    [InlineData("remove-start", true)]
    [InlineData("remove-middle", true)]
    [InlineData("replace", true)]
    [InlineData("move-forward", true)]
    [InlineData("move-backward", true)]
    public void ConversationPanel_IncrementalChangesPreserveContainersAndOrder(string change, bool shuffled)
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var rows = Enumerable.Range(0, 5).Select(index => (ConversationRow)new UserMessageRow($"u{index}",
            $"Message {index}", DateTimeOffset.UtcNow)).ToArray();
        viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(), [], true, rows));
        var window = Host(view, 900, 800);
        try
        {
            var items = view.FindControl<ItemsControl>("TimelineItems")!;
            if (shuffled)
            {
                viewModel.Items.Move(4, 0);
                viewModel.Items.Move(2, 4);
                Pump();
            }
            var containers = viewModel.Items.ToDictionary(item => item, item => items.ContainerFromIndex(viewModel.Items.IndexOf(item)));
            Assert.All(containers.Values, container => Assert.NotNull(container));
            var updated = rows.ToList();
            switch (change)
            {
                case "insert-start":
                case "insert-middle":
                    updated.Insert(change == "insert-start" ? 0 : 2, new SystemNoticeRow("inserted", "notice", "Inserted"));
                    break;
                case "remove-start":
                case "remove-middle":
                    updated.RemoveAt(change == "remove-start" ? 0 : 2);
                    break;
                case "replace":
                    updated[2] = new SystemNoticeRow(rows[2].RowId, "notice", "Replaced");
                    break;
                case "move-forward":
                    viewModel.Items.Move(0, 3);
                    break;
                case "move-backward":
                    viewModel.Items.Move(4, 1);
                    break;
            }
            if (!change.StartsWith("move-", StringComparison.Ordinal))
                viewModel.ApplyUpdate(new ProjectionUpdate(2, TestSnapshots.State(), [], true, updated));
            Pump();

            var panel = Assert.Single(view.GetVisualDescendants().OfType<ConversationPanel>());
            Assert.Equal(viewModel.Items.Count, panel.Children.Count);
            Assert.Equal(viewModel.Items, panel.Children.Select(child => child.DataContext));
            for (var index = 0; index < viewModel.Items.Count; index++)
            {
                var item = viewModel.Items[index];
                var container = items.ContainerFromIndex(index)!;
                Assert.Same(item, container.DataContext);
                Assert.Equal(index, items.IndexFromContainer(container));
                if (containers.TryGetValue(item, out var original))
                    Assert.Same(original, container);
                if (index > 0)
                    Assert.True(panel.Children[index - 1].Bounds.Bottom <= container.Bounds.Top);
            }
            Assert.Equal(panel.Children[^1].Bounds.Bottom, panel.DesiredSize.Height, precision: 5);
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public void ConversationPanel_MixedChangesKeepIndicesAndCachedLayoutConsistent()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 900, 800);
        try
        {
            var random = new Random(1947);
            var items = view.FindControl<ItemsControl>("TimelineItems")!;
            for (var sequence = 0; sequence < 80; sequence++)
            {
                var count = viewModel.Items.Count;
                var operation = count == 0 ? 0 : random.Next(count >= 8 ? 1 : 0, 4);
                var index = random.Next(count + 1);
                var item = TimelineItemFactory.Create(new UserMessageRow($"u{sequence}",
                    string.Join('\n', Enumerable.Repeat($"Message {sequence}", random.Next(1, 4))), DateTimeOffset.UtcNow))!;
                switch (operation)
                {
                    case 0:
                        viewModel.Items.Insert(index, item);
                        break;
                    case 1:
                        viewModel.Items.RemoveAt(index % count);
                        break;
                    case 2:
                        viewModel.Items[index % count] = item;
                        break;
                    case 3:
                        viewModel.Items.Move(index % count, random.Next(count));
                        break;
                }
                Pump();
                var panel = Assert.Single(view.GetVisualDescendants().OfType<ConversationPanel>());
                Assert.Equal(viewModel.Items, panel.Children.Select(child => child.DataContext));
                var bottom = 0d;
                for (var row = 0; row < viewModel.Items.Count; row++)
                {
                    var container = items.ContainerFromIndex(row)!;
                    Assert.Same(viewModel.Items[row], container.DataContext);
                    Assert.Equal(row, items.IndexFromContainer(container));
                    Assert.Equal(bottom, container.Bounds.Top, precision: 5);
                    bottom = container.Bounds.Bottom;
                }
                Assert.Equal(bottom, panel.DesiredSize.Height, precision: 5);
            }
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public void ConversationPanel_RepeatedAgentSnapshotsPreserveVisibleHistory()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var id = StrongId.NewToolCallId();
        var tool = new ToolCallRow("dispatch", id, "Agent",
            JsonSerializer.SerializeToElement(new { description = "Explore", subagent_type = "Explore" }),
            ToolCallStatus.Succeeded, [new ToolResultText("Done")], false, TimeSpan.FromSeconds(1), DateTimeOffset.UtcNow);
        var state = new Alcoler.Contracts.Subagents.SubagentState(StrongId.NewSubagentId(), StrongId.NewSessionId(), "Explore",
            Alcoler.Contracts.Subagents.SubagentStatus.Completed, "Done", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            ParentToolCallId: id, AgentType: "Explore");
        ConversationRow[] rows = [tool, new SystemNoticeRow("agent", "subagent", "Completed", state),
            .. Enumerable.Range(0, 5).Select(index => new UserMessageRow($"u{index}", $"Message {index}", DateTimeOffset.UtcNow))];
        viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(), [], true, rows));
        var window = Host(view, 900, 800);
        try
        {
            var items = view.FindControl<ItemsControl>("TimelineItems")!;
            var original = viewModel.Items.ToArray();
            var containers = Enumerable.Range(0, original.Length).Select(items.ContainerFromIndex).ToArray();
            for (var sequence = 2; sequence <= 4; sequence++)
            {
                viewModel.ApplyUpdate(new ProjectionUpdate(sequence, TestSnapshots.State(), [], true, rows));
                Pump();
                Assert.Equal(original, viewModel.Items);
                Assert.DoesNotContain(viewModel.Items, item => item.RowId == "agent");
                for (var index = 0; index < original.Length; index++)
                {
                    Assert.Same(containers[index], items.ContainerFromIndex(index));
                    Assert.Equal(index, items.IndexFromContainer(containers[index]!));
                }
            }
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task AutoScroll_SmallUpwardWheelIntentCancelsPendingFollow()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 900, 600);
        try
        {
            var text = string.Join("\n\n", Enumerable.Repeat("A long answer keeps streaming while the reader scrolls upward.", 20)) +
                "\n\n```\n" + string.Join("\n", Enumerable.Repeat("var streamed = true;", 20)) + "\n```\n";
            var row = new AssistantMessageRow("a1", StrongId.NewMessageId(),
                [new TextPart(StrongId.NewPartId(), text)], true, DateTimeOffset.UtcNow);
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(TurnPhase.Streaming),
                [new RowAppended(row)], Reset: false));
            await RenderAsync(window);
            var point = new Point(400, 300);
            window.MouseMove(point);
            window.MouseWheel(point, new Vector(0, 0.25));
            await RenderAsync(window);
            var readingOffset = view.Scroller.Offset;
            Assert.InRange(view.Scroller.Extent.Height - view.Scroller.Viewport.Height - readingOffset.Y, 1, 48);
            var nested = view.GetVisualDescendants().OfType<ScrollViewer>().First(scroll => !ReferenceEquals(scroll, view.Scroller));
            nested.RaiseEvent(new ScrollChangedEventArgs(default, new Vector(0, 10), default));
            await RenderAsync(window);
            viewModel.ApplyUpdate(new ProjectionUpdate(2, TestSnapshots.State(TurnPhase.Streaming),
                [new RowUpserted(row with { Parts = [new TextPart(StrongId.NewPartId(), text + "\n\n" + text)] })], Reset: false));
            await RenderAsync(window);
            Assert.Equal(readingOffset, view.Scroller.Offset);
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task AutoScroll_CompletionHeightShrinkDoesNotDisableFollowingForNextTurn()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 900, 600);
        try
        {
            var text = string.Join("\n\n", Enumerable.Repeat("Streaming answer with enough content to fill the timeline.", 60));
            var row = new AssistantMessageRow("a1", StrongId.NewMessageId(),
                [new TextPart(StrongId.NewPartId(), text)], true, DateTimeOffset.UtcNow);
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(TurnPhase.Streaming),
                [new RowAppended(row)], Reset: false));
            await RenderAsync(window);
            viewModel.ApplyUpdate(new ProjectionUpdate(2, TestSnapshots.State(),
                [new RowUpserted(row with { IsStreaming = false })], Reset: false));
            await RenderAsync(window);
            var count = view.AutoScrollCount;
            viewModel.ApplyUpdate(new ProjectionUpdate(3, TestSnapshots.State(),
                [new RowAppended(new UserMessageRow("u2", text, DateTimeOffset.UtcNow))], Reset: false));
            await RenderAsync(window);
            Assert.Equal(count + 1, view.AutoScrollCount);
            Assert.InRange(view.Scroller.Extent.Height - view.Scroller.Viewport.Height - view.Scroller.Offset.Y, 0, 1);
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ScrollBar_DragOwnsPositionDuringStreamingAndResumesFollowingAtBottom()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 900, 600);
        try
        {
            var layout = view.FindControl<ConversationLayout>("TimelineLayout")!;
            var initialWidth = layout.Bounds.Width;
            var text = string.Join("\n\n", Enumerable.Range(0, 60).Select(index =>
                $"Paragraph {index}. Streaming output must not take control of a scrollbar while the reader is dragging it."));
            var assistant = new AssistantMessageRow("a1", StrongId.NewMessageId(),
                [new TextPart(StrongId.NewPartId(), text)], true, DateTimeOffset.UtcNow);
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(TurnPhase.Streaming),
                [new RowAppended(assistant)], Reset: false));
            await RenderAsync(window);
            Assert.Equal(initialWidth, layout.Bounds.Width);
            var bar = Assert.Single(view.Scroller.GetVisualDescendants().OfType<ScrollBar>(),
                control => control.Orientation == Orientation.Vertical && ReferenceEquals(control.TemplatedParent, view.Scroller));
            var thumb = Assert.Single(bar.GetVisualDescendants().OfType<Thumb>());
            var track = Assert.Single(bar.GetVisualDescendants().OfType<Track>());
            Assert.Equal(14, bar.Bounds.Width);
            Assert.Equal(32, thumb.MinHeight);
            Assert.True(thumb.Bounds.Height >= 32);
            Assert.Equal(bar.Bounds.Height, track.Bounds.Height);
            var surface = Assert.Single(thumb.GetVisualDescendants().OfType<Border>(),
                border => border.Name == "ThumbSurface");
            Assert.Equal(8, surface.Bounds.Width);
            await RenderAsync(window);
            var origin = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window)!.Value;
            var hit = Assert.IsAssignableFrom<Visual>(window.InputHitTest(origin));
            Assert.True(ReferenceEquals(hit, thumb) || hit.GetVisualAncestors().Contains(thumb),
                $"Expected scrollbar thumb at {origin}, hit {hit.GetType().Name}; thumb {thumb.Bounds}, scrollbar {bar.Bounds}");
            window.MouseMove(origin);
            window.MouseDown(origin, MouseButton.Left);
            Pump();
            Assert.Contains(":pressed", thumb.Classes);
            window.MouseMove(origin + new Vector(1, 0), RawInputModifiers.LeftMouseButton);
            await RenderAsync(window);
            window.MouseMove(origin, RawInputModifiers.LeftMouseButton);
            await RenderAsync(window);
            var pressedOffset = view.Scroller.Offset;
            var scrollCount = view.AutoScrollCount;

            var updated = assistant with { Parts = [new TextPart(StrongId.NewPartId(), text + "\n\n" + text)] };
            viewModel.ApplyUpdate(new ProjectionUpdate(2, TestSnapshots.State(TurnPhase.Streaming),
                [new RowUpserted(updated)], Reset: false));
            await RenderAsync(window);
            Assert.Equal(pressedOffset, view.Scroller.Offset);
            Assert.True(view.Scroller.Extent.Height - view.Scroller.Viewport.Height - view.Scroller.Offset.Y > 48);
            Assert.Equal(scrollCount, view.AutoScrollCount);
            window.MouseMove(origin - new Vector(0, 80), RawInputModifiers.LeftMouseButton);
            await RenderAsync(window);
            Assert.True(view.Scroller.Offset.Y < pressedOffset.Y);
            var draggedOffset = view.Scroller.Offset;
            window.MouseUp(origin - new Vector(0, 80), MouseButton.Left);
            Pump();

            viewModel.ApplyUpdate(new ProjectionUpdate(3, TestSnapshots.State(TurnPhase.Streaming),
                [new RowUpserted(updated with { Parts = [new TextPart(StrongId.NewPartId(), text + "\n\n" + text + "\n\nMore output.")] })],
                Reset: false));
            await RenderAsync(window);
            Assert.Equal(draggedOffset, view.Scroller.Offset);

            var trackBottom = track.TranslatePoint(new Point(track.Bounds.Width / 2, track.Bounds.Height - 1), window)!.Value;
            var currentThumb = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window)!.Value;
            window.MouseMove(currentThumb);
            window.MouseDown(currentThumb, MouseButton.Left);
            window.MouseMove(trackBottom, RawInputModifiers.LeftMouseButton);
            window.MouseUp(trackBottom, MouseButton.Left);
            await RenderAsync(window);
            Assert.InRange(view.Scroller.Extent.Height - view.Scroller.Viewport.Height - view.Scroller.Offset.Y, 0, 1);
            viewModel.ApplyUpdate(new ProjectionUpdate(4, TestSnapshots.State(TurnPhase.Streaming),
                [new RowUpserted(updated with { Parts = [new TextPart(StrongId.NewPartId(), text + "\n\n" + text + "\n\n" + text)] })],
                Reset: false));
            await RenderAsync(window);
            Assert.InRange(view.Scroller.Extent.Height - view.Scroller.Viewport.Height - view.Scroller.Offset.Y, 0, 1);
            Assert.Equal(14, bar.Bounds.Width);
            Assert.Equal(8, surface.Bounds.Width);
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    [AvaloniaFact]
    public void WorkingIndicator_FollowsTurnActivity()
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 900, 600);
        try
        {
            var bar = Assert.Single(view.GetVisualDescendants().OfType<Border>(),
                b => b.Classes.Contains("workingBar"));
            Assert.False(bar.IsVisible);
            var phases = new[]
            {
                (TurnPhase.AwaitingModel, "Waiting for model", true),
                (TurnPhase.Streaming, "Generating response", true),
                (TurnPhase.ExecutingTools, "Running tools", true),
                (TurnPhase.AwaitingPermission, "Waiting for permission", false),
                (TurnPhase.AwaitingInteraction, "Waiting for your answer", false),
                (TurnPhase.AwaitingModel, "Waiting for model", true),
            };
            long sequence = 0;
            foreach (var (phase, text, running) in phases)
            {
                var state = TestSnapshots.State(phase);
                viewModel.ApplyUpdate(new ProjectionUpdate(++sequence, state, [new StatePatched(state)], Reset: false));
                Pump();

                Assert.True(bar.IsVisible);
                Assert.Equal(running, bar.Classes.Contains("running"));
                Assert.Equal(text, Avalonia.Automation.AutomationProperties.GetName(bar));
                var label = Assert.Single(bar.GetVisualDescendants().OfType<TextBlock>());
                Assert.Equal(text, label.Text);
                Assert.Equal(14, label.FontSize);
                Assert.Equal(FontWeight.Medium, label.FontWeight);
                var dots = bar.GetVisualDescendants().OfType<Border>()
                    .Where(border => border.Classes.Contains("workingDot")).ToArray();
                Assert.Equal(3, dots.Length);
                Assert.All(dots, dot => Assert.Equal(running, dot.IsEffectivelyVisible));
                Assert.Equal(!running, Assert.Single(bar.GetVisualDescendants().OfType<Ellipse>()).IsEffectivelyVisible);
                AssertWithin(label, bar);
            }

            foreach (var phase in new[] { TurnPhase.Idle, TurnPhase.Error })
            {
                var state = TestSnapshots.State(phase);
                viewModel.ApplyUpdate(new ProjectionUpdate(++sequence, state, [new StatePatched(state)], Reset: false));
                Pump();
                Assert.False(bar.IsVisible);
                Assert.DoesNotContain("running", bar.Classes);
            }
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    private static Button ToolHeader(TimelineView view, ToolCallItemViewModel item) =>
        Assert.Single(view.GetVisualDescendants().OfType<Button>(),
            button => button.Classes.Contains("toolRow") && ReferenceEquals(button.DataContext, item));

    private static void AssertHeaderDuration(Button header, string expected)
    {
        var duration = Assert.Single(header.GetVisualDescendants().OfType<TextBlock>(),
            block => block.Text == expected && block.IsEffectivelyVisible);
        Assert.True(duration.Bounds.Width > 0 && duration.Bounds.Height > 0);
        Assert.Equal($"Elapsed time {expected}", Avalonia.Automation.AutomationProperties.GetName(duration));
        AssertWithin(duration, header);
    }

    private static void AssertWithin(Control child, Control parent)
    {
        var translated = child.TranslatePoint(default, parent);
        Assert.True(translated.HasValue,
            $"{child.GetType().Name} is not attached to the same visual tree as {parent.GetType().Name}");
        var origin = translated.Value;
        Assert.True(origin.X >= -1 && origin.X + child.Bounds.Width <= parent.Bounds.Width + 1,
            $"{child.GetType().Name} escapes {parent.GetType().Name}: x {origin.X}, width {child.Bounds.Width}, parent {parent.Bounds.Width}");
    }

    private static string StreamingText(TimelineView view)
    {
        var chunks = string.Concat(view.GetVisualDescendants().OfType<ConversationMarkdownFragment>()
            .Select(fragment => fragment.Markdown));
        var tail = view.GetVisualDescendants().OfType<SelectableTextBlock>()
            .FirstOrDefault(block => block.Classes.Contains("streamingTail"));
        return chunks + (tail?.Text ?? string.Empty);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MarkdownSelection_CopiesSelectedTextWithoutTrailingNewline(bool streaming)
    {
        EnsureFluentTheme();
        var (view, viewModel, store) = CreateTimeline();
        var window = Host(view, 900, 1000);
        try
        {
            const string text = "The quick brown fox jumps over the lazy dog.";
            viewModel.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(streaming ? TurnPhase.Streaming : TurnPhase.Idle),
                [new RowAppended(new AssistantMessageRow("a1", StrongId.NewMessageId(),
                    [new TextPart(StrongId.NewPartId(), text + "\n\nTail")], streaming, DateTimeOffset.UtcNow))],
                Reset: false));
            Pump();
            await RenderAsync(window);

            var body = Assert.Single(view.GetVisualDescendants().OfType<ColorTextBlock.Avalonia.CTextBlock>(),
                block => block.Text == text);
            var start = body.TranslatePoint(new Point(1, body.Bounds.Height / 2), window)!.Value;
            var end = body.TranslatePoint(new Point(body.Bounds.Width - 1, body.Bounds.Height / 2), window)!.Value;
            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end);
            window.MouseUp(end, MouseButton.Left);
            Pump();

            var selection = Assert.IsAssignableFrom<ColorTextBlock.Avalonia.Selection>(body.Selection);
            Assert.Equal(0, selection.From);
            Assert.Equal(text.Length, selection.To);
            await window.Clipboard!.SetTextAsync("not the selection");
            window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
            window.KeyReleaseQwerty(PhysicalKey.C, RawInputModifiers.Control);
            Pump();
            Assert.Equal(text, await window.Clipboard.GetTextAsync());
        }
        finally
        {
            window.Close();
            viewModel.Dispose();
            store.Dispose();
        }
    }

    private async Task<ColorTextBlock.Avalonia.CTextBlock> WaitForParagraphAsync(Window window, TimelineView view, string text)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (true)
        {
            await RenderAsync(window);
            var paragraph = view.GetVisualDescendants().OfType<ColorTextBlock.Avalonia.CTextBlock>()
                .SingleOrDefault(block => block.Text == text);
            if (paragraph is not null)
            {
                return paragraph;
            }
            Assert.True(DateTime.UtcNow < deadline, $"Streaming paragraph did not materialize; {DescribeTimeline(view)}");
            await Task.Delay(10);
        }
    }

    private static string DescribeTimeline(TimelineView view)
    {
        var panel = Assert.Single(view.GetVisualDescendants().OfType<VirtualizingPanel>());
        var rows = string.Join(", ", panel.Children.Select(control =>
            $"{(control.DataContext as TimelineItemViewModel)?.RowId}:{control.Bounds}"));
        return $"offset {view.Scroller.Offset}, extent {view.Scroller.Extent}, viewport {view.Scroller.Viewport}, " +
            $"realized {panel.Children.Count}, rows [{rows}]";
    }

    private async Task RenderAsync(Window window)
    {
        Pump();
        var visual = ElementComposition.GetElementVisual(window)!;
        var rendered = visual.Compositor.RequestCompositionBatchCommitAsync().Rendered;
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        await rendered.WaitAsync(TimeSpan.FromSeconds(5));
        Pump();
    }

    private async Task ClickAsync(Window window, Control control)
    {
        await RenderAsync(window);
        Assert.True(control.IsEffectivelyVisible);
        Assert.True(control.IsEffectivelyEnabled);
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        Assert.True(new Rect(window.ClientSize).Contains(point));
        var hit = Assert.IsAssignableFrom<Visual>(window.InputHitTest(point));
        Assert.True(ReferenceEquals(hit, control) || hit.GetVisualAncestors().Contains(control),
            $"Expected {control.GetType().Name} at {point}, hit {hit.GetType().Name}.");
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Pump();
    }

    private static void EnsureFluentTheme()
    {
        if (Application.Current is not { } app)
        {
            return;
        }
        app.RequestedThemeVariant = ThemeVariant.Dark;
        if (!app.Styles.OfType<FluentTheme>().Any())
        {
            app.Styles.Add(new FluentTheme());
        }
    }

    private static (TimelineView View, ConversationViewModel ViewModel, ProjectionStore Store) CreateTimeline()
    {
        var runtime = new FakeAgentRuntime();
        var sessionId = new SessionId(Guid.NewGuid().ToString("N"));
        var projection = runtime.RegisterSession(sessionId, new ConversationSnapshot(0, 1, [], TestSnapshots.State()));
        var store = new ProjectionStore(() => projection, sessionId, InlineUiScheduler.Instance, TestSnapshots.State());
        var viewModel = new ConversationViewModel(runtime, store);
        var view = new TimelineView { DataContext = viewModel };
        return (view, viewModel, store);
    }

    private Window Host(TimelineView view, double width, double height)
    {
        _window = new Window { Width = width, Height = height, Content = view };
        _window.Show();
        Pump();
        return _window;
    }

    private void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        _window?.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        _window?.UpdateLayout();
    }
}

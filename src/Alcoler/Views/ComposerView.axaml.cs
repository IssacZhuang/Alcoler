using System.ComponentModel;
using Alcoler.Contracts.Events;
using Alcoler.Contracts.Models;
using Alcoler.Localization;
using Alcoler.Ui;
using Alcoler.ViewModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;

namespace Alcoler.Views;

public partial class ComposerView : UserControl
{
    private IComposerHost? _observed;
    private ConversationStatusViewModel? _observedStatus;
    private WorkbenchViewModel? _workbench;
    private Window? _owner;
    private readonly ProviderUsageViewModel _providerUsage = new();
    private readonly ProviderUsageView _providerUsageView;
    private readonly ComposerSkillCatalog _skills = new();
    private string? _dismissedSkillToken;
    private bool _recallingHistory;
    private string? _historyRecallText;
    private IReadOnlyList<ModelChoice>? _modelMenuSource;
    private MenuFlyout? _builtModelMenu;
    private readonly List<ModelMenuGroup> _modelMenuGroups = [];
    private readonly List<string> _thoughtMenuLevels = [];
    private readonly List<MenuItem> _thoughtMenuItems = [];
    private TextPresenter? _inputPresenter;

    private sealed class ModelMenuGroup
    {
        public required string ProviderId { get; init; }
        public required MenuItem ProviderItem { get; init; }
        public required List<ModelMenuItem> Models { get; init; }
    }

    private sealed record ModelMenuItem(ModelChoice Choice, MenuItem Item, TextBlock Name, TextBlock? Vision);

    public ComposerView()
    {
        // The generated InitializeComponent(bool) overload wires x:Name fields; a manual parameterless overload would shadow it.
        InitializeComponent(true);
        _providerUsageView = new ProviderUsageView { DataContext = _providerUsage };
        ContextUsageHost.QuotaContent = _providerUsageView;
        ContextUsageHost.PopoverOpened += (_, _) => _ = _providerUsage.RefreshAsync();
        // Tunneling is required to observe plain Enter before the TextBox consumes it as a newline.
        InputBox.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        InputBox.PastingFromClipboard += OnPastingFromClipboard;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DropEvent, OnDrop, RoutingStrategies.Bubble, handledEventsToo: true);
        InputBox.TemplateApplied += (_, _) => _inputPresenter = FindInputPresenter();
        InputBox.TextChanged += (_, _) => UpdateSkillSuggestions();
        InputBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.CaretIndexProperty)
                UpdateSkillSuggestions();
        };
        SkillSuggestions.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left && e.Source is Control source
                && (source is ListBoxItem || source.FindAncestorOfType<ListBoxItem>() is not null))
                ApplySelectedSkill();
        };
        DataContextChanged += (_, _) => ObserveConversation();
        SizeChanged += (_, _) => Classes.Set("compact", Bounds.Width < 560);
        ModeSelector.Click += (_, _) => ClosePickers(ModelSelector, ThoughtLevelSelector);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (e.Root is Window owner)
        {
            if (_owner != owner)
            {
                if (_owner is not null)
                    _owner.Closed -= OnOwnerClosed;
                _owner = owner;
                owner.Closed += OnOwnerClosed;
            }
            _workbench = owner.DataContext as WorkbenchViewModel;
        }
        ObserveConversation();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Unobserve();
        _workbench = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnOwnerClosed(object? sender, EventArgs e)
    {
        _providerUsage.Dispose();
        if (_owner is not null)
            _owner.Closed -= OnOwnerClosed;
        _owner = null;
    }

    private void Unobserve()
    {
        if (_observed is null)
            return;
        _observed.PropertyChanged -= OnConversationPropertyChanged;
        _observed.Composer.PropertyChanged -= OnComposerPropertyChanged;
        _observed = null;
        UnobserveStatus();
    }

    private void UnobserveStatus()
    {
        if (_observedStatus is null)
            return;
        _observedStatus.PropertyChanged -= OnStatusPropertyChanged;
        _observedStatus = null;
    }

    private void ObserveStatus()
    {
        UnobserveStatus();
        _observedStatus = (DataContext as ConversationViewModel)?.Status;
        if (_observedStatus is not null)
        {
            _observedStatus.PropertyChanged += OnStatusPropertyChanged;
        }
        UpdateStatusTrigger();
    }

    private void OnStatusPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(ConversationStatusViewModel.HasRunningActivities)
                or nameof(ConversationStatusViewModel.RunningActivityCountText))
        {
            UpdateStatusTrigger();
        }
    }

    private void UpdateStatusTrigger()
    {
        var status = _observedStatus;
        StatusTrigger.IsVisible = status?.HasRunningActivities == true;
        StatusTriggerText.Text = status?.RunningActivityCountText ?? string.Empty;
    }

    private void OnStatusClick(object? sender, RoutedEventArgs e)
    {
        if (_observedStatus?.HasRunningActivities == true)
        {
            StatusRequested?.Invoke();
        }
        e.Handled = true;
    }

    private void ObserveConversation()
    {
        Unobserve();
        _observed = ViewModel;
        if (_observed is not null)
        {
            _observed.PropertyChanged += OnConversationPropertyChanged;
            _observed.Composer.PropertyChanged += OnComposerPropertyChanged;
            _observed.Composer.ConfigureWorkspace(_observed.WorkspaceRoot);
        }
        ObserveStatus();
        _dismissedSkillToken = null;
        _historyRecallText = null;
        SkillPanel.IsVisible = false;
        SynchronizeModel();
        BuildThoughtMenu();
    }

    private void OnConversationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IComposerHost.ModelText) or nameof(IComposerHost.CurrentSelection))
            SynchronizeModel();
        if (e.PropertyName is nameof(IComposerHost.ThoughtLevels) or nameof(IComposerHost.ThoughtLevel))
            BuildThoughtMenu();
        if (e.PropertyName == nameof(IComposerHost.WorkspaceRoot) && ViewModel is { } host)
            host.Composer.ConfigureWorkspace(host.WorkspaceRoot);
    }

    private void OnComposerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ComposerViewModel.Mode) or nameof(ComposerViewModel.PlanEnabled))
        {
            ModeSelector.Flyout?.Hide();
            InputBox.Focus();
        }
    }

    private void SynchronizeModel()
    {
        var selection = ViewModel?.CurrentSelection;
        var choice = _workbench?.ModelChoices.FirstOrDefault(choice =>
            choice.ProviderId == selection?.ProviderId && choice.ModelId == selection.ModelId);
        if (choice is not null)
            ViewModel?.ConfigureModel(choice);
        var provider = selection is not null ? _workbench?.FindProvider(selection.ProviderId) : null;
        ModelLabel.Text = selection is null ? ViewModel?.ModelText : $"{provider?.Label ?? selection.ProviderId}/{selection.ModelId}";
        ToolTip.SetTip(ModelSelector, ModelLabel.Text);
        _providerUsage.Configure(provider?.EffectiveId, provider?.BaseUrl, provider?.ApiKey);
        BuildModelMenu();
    }

    private IComposerHost? ViewModel => DataContext as IComposerHost;

    public void FocusInput() => InputBox.Focus();

    public event Action? StatusRequested;

    private static void ClosePickers(params Button[] buttons)
    {
        foreach (var button in buttons)
            button.Flyout?.Hide();
    }

    private void OnModelPickerClick(object? sender, RoutedEventArgs e)
    {
        ClosePickers(ModeSelector, ThoughtLevelSelector);
        BuildModelMenu();
    }

    private void BuildModelMenu()
    {
        if (ModelSelector.Flyout is not MenuFlyout menu)
            return;
        var choices = _workbench?.ModelChoices ?? Array.Empty<ModelChoice>();
        if (ReferenceEquals(_modelMenuSource, choices) && ReferenceEquals(_builtModelMenu, menu))
        {
            UpdateModelMenuSelection();
            return;
        }

        menu.Items.Clear();
        _modelMenuGroups.Clear();
        foreach (var group in choices.GroupBy(choice => choice.ProviderId))
        {
            var provider = new MenuItem
            {
                Header = _workbench?.FindProvider(group.Key)?.Label ?? group.Key,
                ToggleType = MenuItemToggleType.CheckBox,
                MinWidth = 190,
            };
            var modelItems = new List<ModelMenuItem>();
            foreach (var choice in group)
            {
                var header = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
                var name = new TextBlock { Text = choice.ModelId };
                header.Children.Add(name);
                TextBlock? vision = null;
                if (choice.Properties?.SupportsImage == true)
                {
                    vision = new TextBlock { Text = Loc.Get("composer_vision"), FontSize = 11, Opacity = .6 };
                    header.Children.Add(vision);
                }
                if (choice.SupportsAudio)
                    header.Children.Add(new TextBlock { Text = Loc.Get("models_audio"), FontSize = 11, Opacity = .6 });
                if (choice.SupportsVideo)
                    header.Children.Add(new TextBlock { Text = Loc.Get("models_video"), FontSize = 11, Opacity = .6 });
                var item = new MenuItem
                {
                    Header = header,
                    Tag = choice,
                    ToggleType = MenuItemToggleType.Radio,
                    MinWidth = 190,
                };
                item.Click += OnModelSelected;
                provider.Items.Add(item);
                modelItems.Add(new ModelMenuItem(choice, item, name, vision));
            }
            menu.Items.Add(provider);
            _modelMenuGroups.Add(new ModelMenuGroup
            {
                ProviderId = group.Key,
                ProviderItem = provider,
                Models = modelItems,
            });
        }
        if (menu.Items.Count > 0)
            menu.Items.Add(new Separator());
        var manage = new MenuItem { Header = Loc.Get("composer_manage_models"), MinWidth = 190 };
        manage.Click += async (_, _) =>
        {
            menu.Hide();
            if (_owner?.GetVisualDescendants().OfType<SidebarView>().FirstOrDefault() is { } sidebar)
                await sidebar.ShowSettingsAsync();
        };
        menu.Items.Add(manage);
        _modelMenuSource = choices;
        _builtModelMenu = menu;
        UpdateModelMenuSelection();
    }

    private void UpdateModelMenuSelection()
    {
        var selection = ViewModel?.CurrentSelection;
        foreach (var group in _modelMenuGroups)
        {
            group.ProviderItem.Header = _workbench?.FindProvider(group.ProviderId)?.Label ?? group.ProviderId;
            group.ProviderItem.IsChecked = selection?.ProviderId == group.ProviderId;
            foreach (var model in group.Models)
            {
                model.Name.Text = model.Choice.ModelId;
                if (model.Vision is not null)
                    model.Vision.IsVisible = model.Choice.Properties?.SupportsImage == true;
                model.Item.IsChecked = selection is { } selected
                    && selected.ProviderId == model.Choice.ProviderId && selected.ModelId == model.Choice.ModelId;
            }
        }
    }

    private void BuildThoughtMenu()
    {
        var levels = ViewModel?.ThoughtLevels ?? [];
        ThoughtChevron.IsVisible = levels.Count > 1;
        if (levels.Count <= 1)
        {
            ThoughtLevelSelector.Flyout?.Hide();
            ThoughtLevelSelector.Flyout = null;
            _thoughtMenuLevels.Clear();
            _thoughtMenuItems.Clear();
            return;
        }

        var rebuild = false;
        if (ThoughtLevelSelector.Flyout is not MenuFlyout menu)
        {
            menu = new MenuFlyout { Placement = PlacementMode.TopEdgeAlignedLeft };
            ThoughtLevelSelector.Flyout = menu;
            _thoughtMenuLevels.Clear();
            _thoughtMenuItems.Clear();
            rebuild = true;
        }
        if (!rebuild && _thoughtMenuLevels.Count == levels.Count)
        {
            for (var index = 0; index < levels.Count; index++)
            {
                if (!string.Equals(_thoughtMenuLevels[index], levels[index], StringComparison.Ordinal))
                {
                    rebuild = true;
                    break;
                }
            }
        }
        else if (!rebuild)
        {
            rebuild = true;
        }

        if (rebuild)
        {
            menu.Items.Clear();
            _thoughtMenuLevels.Clear();
            _thoughtMenuItems.Clear();
            foreach (var level in levels)
            {
                var item = new MenuItem
                {
                    Header = level,
                    ToggleType = MenuItemToggleType.Radio,
                    MinWidth = 130,
                };
                item.Click += (_, _) =>
                {
                    if (ViewModel is { } host)
                        host.ThoughtLevel = level;
                    menu.Hide();
                    InputBox.Focus();
                };
                menu.Items.Add(item);
                _thoughtMenuLevels.Add(level);
                _thoughtMenuItems.Add(item);
            }
        }

        for (var index = 0; index < _thoughtMenuItems.Count; index++)
            _thoughtMenuItems[index].IsChecked = _thoughtMenuLevels[index] == ViewModel?.ThoughtLevel;
    }

    private void OnThoughtPickerClick(object? sender, RoutedEventArgs e)
    {
        ClosePickers(ModeSelector, ModelSelector);
        if (ViewModel?.ThoughtLevels.Count <= 1)
            ThoughtLevelSelector.Flyout?.Hide();
    }

    private bool IsComposing
    {
        get
        {
            _inputPresenter ??= FindInputPresenter();
            return _inputPresenter is { } presenter && !string.IsNullOrEmpty(presenter.PreeditText);
        }
    }

    private TextPresenter? FindInputPresenter() =>
        InputBox.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (IsComposing)
            return;
        if (e.Key == Key.T && e.KeyModifiers == KeyModifiers.Control && ViewModel is { } reasoningHost)
        {
            var levels = reasoningHost.ThoughtLevels;
            if (levels.Count > 0)
            {
                var index = levels.ToList().IndexOf(reasoningHost.ThoughtLevel);
                reasoningHost.ThoughtLevel = levels[(index + 1) % levels.Count];
                e.Handled = true;
            }
            return;
        }
        if (e.KeyModifiers == KeyModifiers.None && SkillPanel.IsVisible)
        {
            if (e.Key is Key.Up or Key.Down)
            {
                SkillSuggestions.SelectedIndex = Math.Clamp(SkillSuggestions.SelectedIndex + (e.Key == Key.Up ? -1 : 1),
                    0, SkillSuggestions.ItemCount - 1);
                SkillSuggestions.ScrollIntoView(SkillSuggestions.SelectedItem!);
                e.Handled = true;
                return;
            }
            if (e.Key is Key.Enter or Key.Tab)
            {
                ApplySelectedSkill();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape)
            {
                _dismissedSkillToken = ActiveSkillToken()?.Token;
                SkillPanel.IsVisible = false;
                e.Handled = true;
                return;
            }
        }
        if (e.KeyModifiers == KeyModifiers.None && e.Key is Key.Up or Key.Down && ViewModel is { } historyHost)
        {
            _recallingHistory = true;
            try
            {
                if (historyHost.Composer.RecallHistory(e.Key == Key.Up))
                {
                    SkillPanel.IsVisible = false;
                    _historyRecallText = historyHost.Composer.Draft;
                    InputBox.CaretIndex = InputBox.Text?.Length ?? 0;
                    e.Handled = true;
                }
            }
            finally
            {
                _recallingHistory = false;
            }
            return;
        }
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            return;
        e.Handled = true;
        if (ViewModel is { Composer.CanSend: true } viewModel)
            _ = viewModel.SendAsync();
    }

    private (int Start, int End, string Token)? ActiveSkillToken()
    {
        var text = InputBox.Text ?? string.Empty;
        if (InputBox.SelectionStart != InputBox.SelectionEnd)
            return null;
        var span = text.AsSpan();
        var caret = Math.Clamp(InputBox.CaretIndex, 0, span.Length);
        var start = caret;
        while (start > 0 && !char.IsWhiteSpace(span[start - 1]))
            start--;
        var end = caret;
        while (end < span.Length && !char.IsWhiteSpace(span[end]))
            end++;
        if (start == end || span[start] != '/' || caret <= start)
            return null;
        var token = span[start..end];
        for (var index = 1; index < token.Length; index++)
        {
            if (token[index] is '/' or '@' or '$' or '#')
                return null;
        }
        return (start, end, token.ToString());
    }

    private void UpdateSkillSuggestions()
    {
        if (_historyRecallText == InputBox.Text)
        {
            SkillPanel.IsVisible = false;
            return;
        }
        _historyRecallText = null;
        if (_recallingHistory || IsComposing || ViewModel is not { } host
            || ActiveSkillToken() is not { } token || token.Token == _dismissedSkillToken)
        {
            SkillPanel.IsVisible = false;
            return;
        }
        _dismissedSkillToken = null;
        List<ComposerSkillEntry> entries = [];
        foreach (var (name, description) in ComposerCommands.SuggestionsFor(token.Token))
        {
            entries.Add(new ComposerSkillEntry(name, description, string.Empty)
            {
                IsCommand = true,
            });
        }
        if (!string.IsNullOrWhiteSpace(host.WorkspaceRoot))
        {
            foreach (var skill in _skills.Query(host.WorkspaceRoot, token.Token, _workbench?.DisabledSkillPaths))
            {
                if (!ComposerCommands.IsBuiltIn(skill.Name))
                    entries.Add(skill);
            }
        }
        SkillSuggestions.ItemsSource = entries;
        SkillSuggestions.SelectedIndex = entries.Count > 0 ? 0 : -1;
        SkillPanel.IsVisible = entries.Count > 0;
    }

    private void ApplySelectedSkill()
    {
        if (ViewModel is not { } host || SkillSuggestions.SelectedItem is not ComposerSkillEntry skill
            || ActiveSkillToken() is not { } token)
            return;
        var text = InputBox.Text ?? string.Empty;
        var replacement = $"/{skill.Name} ";
        _dismissedSkillToken = $"/{skill.Name}";
        host.Composer.Draft = text[..token.Start] + replacement + text[token.End..];
        InputBox.CaretIndex = token.Start + replacement.Length;
        SkillPanel.IsVisible = false;
        InputBox.Focus();
    }

    private async void OnAttachClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
            return;
        var title = Loc.Get("composer_attach");
        await AttachAsync(async remaining =>
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = true,
                FileTypeFilter = [new FilePickerFileType(title)
                {
                    Patterns = ["*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp", "*.bmp",
                        .. MediaFormats.Extensions.Select(extension => $"*.{extension}")],
                    AppleUniformTypeIdentifiers = ["public.image", "public.audio", "public.movie"],
                    MimeTypes = ["image/*", "audio/*", "video/*"],
                }],
            });
            return await ComposerClipboardImages.ReadFilesAsync(files, remaining);
        });
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (!e.Data.Contains(DataFormats.Files))
            return;
        e.DragEffects = ViewModel is { Composer.IsAttaching: false } ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (!e.Data.Contains(DataFormats.Files))
            return;
        e.Handled = true;
        await AttachAsync(remaining => ComposerClipboardImages.ReadFilesAsync(e.Data.GetFiles() ?? [], remaining));
    }

    private async Task AttachAsync(Func<int, Task<ComposerAttachmentBatch>> read)
    {
        if (ViewModel?.Composer is not { IsAttaching: false } composer)
            return;
        composer.IsAttaching = true;
        try
        {
            using var batch = await read(composer.RemainingAttachments);
            if (ReferenceEquals(composer, ViewModel?.Composer))
            {
                if (batch.Count > 0 || batch.HasUnsupported)
                    batch.TransferTo(composer);
                InputBox.Focus();
            }
        }
        catch (Exception exception)
        {
            composer.InputError = Loc.Get("composer_attach_failed", exception.Message);
        }
        finally
        {
            composer.IsAttaching = false;
        }
    }

    private async void OnPastingFromClipboard(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } host || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;
        e.Handled = true;
        await AttachAsync(async remaining =>
        {
            var batch = await ComposerClipboardImages.ReadAttachmentsAsync(clipboard, remaining);
            if (batch.Count == 0 && !batch.HasUnsupported && await clipboard.GetTextAsync() is { } text && ReferenceEquals(host, ViewModel))
            {
                var current = InputBox.Text ?? string.Empty;
                var start = Math.Min(InputBox.SelectionStart, InputBox.SelectionEnd);
                var end = Math.Max(InputBox.SelectionStart, InputBox.SelectionEnd);
                host.Composer.Draft = current[..start] + text + current[end..];
                InputBox.CaretIndex = start + text.Length;
            }
            return batch;
        });
    }

    private async void OnPreviewMediaClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ComposerMediaAttachment media } && _workbench is { } workbench)
            await workbench.OpenMediaPreviewAsync(media.Name, media.MimeType, () => ValueTask.FromResult<Stream?>(media.OpenRead()));
    }

    private void OnRemoveMediaClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ComposerMediaAttachment media })
            ViewModel?.Composer.RemoveAttachment(media);
    }

    private async void OnPreviewImageClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ComposerImageAttachment image }
            && TopLevel.GetTopLevel(this) is Window owner)
            await ImageViewerOverlay.ShowAsync(owner, image);
    }

    private void OnRemoveImageClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ComposerImageAttachment image })
            ViewModel?.Composer.RemoveAttachment(image);
    }

    private void OnSendClick(object? sender, RoutedEventArgs e) => _ = ViewModel?.SendAsync();

    private void OnSendQueuedNowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: QueuedInput input })
            _ = ViewModel?.SendQueuedNowAsync(input);
    }

    private void OnWithdrawQueuedClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: QueuedInput input })
            _ = ViewModel?.WithdrawQueuedInputAsync(input);
    }

    private void OnDeleteQueuedClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: QueuedInput input })
            _ = ViewModel?.DeleteQueuedInputAsync(input);
    }

    private void OnStopClick(object? sender, RoutedEventArgs e) => _ = ViewModel?.StopAsync();

    private void OnModelSelected(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: ModelChoice choice })
            SelectModel(choice);
    }

    internal void SelectModel(ModelChoice choice)
    {
        if (ViewModel is not { } host)
            return;
        host.ConfigureModel(choice, useDefaultReasoning: true);
        _ = host.SwitchModelAsync(host.ApplyThoughtLevel(choice.Selection));
        ModelSelector.Flyout?.Hide();
        InputBox.Focus();
    }
}

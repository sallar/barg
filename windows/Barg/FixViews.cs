using BargCore;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Windows.System;
using Run = Microsoft.UI.Xaml.Documents.Run;

namespace Barg;

// "Fix with AI": what happens before, during and after a run. The same structure and copy as on the Mac.

/// Before: says what a run sends, where and for how much. The primary button starts it.
sealed partial class FixDialog : ContentDialog
{
    /// The user wants another service instead.
    public bool WantsChange { get; private set; }

    /// `isRest`: only the pages an earlier run missed; its changes stay. `replacesFixes`: a new run starts from the text as it was read, without the changes of the last one.
    public FixDialog(XamlRoot root, AISetup setup, FixableBook book, AIService service, bool isRest, bool replacesFixes)
    {
        var estimate = setup.Models.Estimate(service.Model, book.Pages, book.Reader);
        bool isCustom = service.Address is not null;
        string pages = $"{book.PageCount:N0} {(book.PageCount == 1 ? "page" : "pages")}";
        string receiver = service.Address?.Host ?? service.Provider.Name;
        XamlRoot = root;
        Title = isRest ? "Fix the Remaining Pages with AI" : "Fix This Book with AI";
        PrimaryButtonText = "Send Text and Fix";
        CloseButtonText = "Cancel";
        DefaultButton = ContentDialogButton.Primary;

        var change = new Button { Content = "Change…" };
        change.Click += (_, _) => { WantsChange = true; Hide(); };
        var facts = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                Fact("Service", isCustom ? service.Model.Name : $"{service.Model.Name}, {service.Provider.Name}", change),
                new Border { Style = Styles.Get("Divider") },
                Fact("Estimated cost", estimate?.CostText ?? "Not known"),
                new Border { Style = Styles.Get("Divider") },
                Fact("Estimated time", estimate?.TimeText ?? "Not known"),
            },
        };
        var points = new StackPanel { Spacing = 12 };
        points.Children.Add(Point("\uE898", $" The page images stay on this PC. {service.Provider.DataPolicy}", $"The text of {pages} goes to {receiver}."));
        points.Children.Add(Point("\uE73E", "Barg checks every change against the page image. The ones it can confirm go into your book, and you can undo them. The others are only suggested."));
        if (estimate is not null) points.Children.Add(Point("\uE8C7", "The cost is charged to your own account. It can be half as much as the estimate, or two and a half times as much."));
        if (replacesFixes) points.Children.Add(Point("\uE7A7", "This starts again from the original text and replaces the changes you have now."));
        var content = new StackPanel
        {
            Spacing = 16,
            Width = 440,
            Children =
            {
                new TextBlock { Text = book.Title, Style = Styles.Get("SecondaryBody"), FontFamily = Ui.PersianFont, TextWrapping = TextWrapping.Wrap, MaxLines = 2 },
                new Border { Style = Styles.Get("Card"), Child = facts },
                points,
            },
        };
        if (service.Provider.PolicyPages is [var policy, ..])
            content.Children.Add(new TextBlock { Inlines = { AIServiceDialog.Link($"How {service.Provider.Name} handles your text", policy) } });
        Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        // The dialog gives the focus to "Change…" some time after Opened, and Enter would press that.
        void StartOnPrimary(object sender, RoutedEventArgs e)
        {
            change.GotFocus -= StartOnPrimary;
            (GetTemplateChild("PrimaryButton") as Button)?.Focus(FocusState.Programmatic);
        }
        change.GotFocus += StartOnPrimary;
    }

    static Grid Fact(string title, string value, Button? action = null)
    {
        var text = new TextBlock { Text = value, Style = Styles.Get("SecondaryBody"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(text, 1);
        var grid = new Grid
        {
            ColumnSpacing = 12,
            ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
            Children = { new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center }, text },
        };
        if (action is null) return grid;
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(action, 2);
        grid.Children.Add(action);
        return grid;
    }

    static Grid Point(string glyph, string text, string? strong = null)
    {
        var body = new TextBlock { TextWrapping = TextWrapping.Wrap };
        if (strong is not null) body.Inlines.Add(new Run { Text = strong, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        body.Inlines.Add(new Run { Text = text });
        Grid.SetColumn(body, 1);
        return new Grid
        {
            ColumnSpacing = 12,
            ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition() },
            Children = { new FontIcon { Glyph = glyph, FontSize = 16, Style = Styles.Get("AccentIcon"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) }, body },
        };
    }
}

/// During: how far it is, and what it has cost so far.
sealed partial class FixingView : Grid
{
    readonly TextBlock title = new();
    readonly ProgressBar bar = new() { Maximum = 1 };
    readonly TextBlock pages = new() { Style = Styles.Get("SecondaryCaption") };
    readonly TextBlock remaining = new() { Style = Styles.Get("SecondaryCaption"), HorizontalAlignment = HorizontalAlignment.Right };
    readonly TextBlock found = new() { Style = Styles.Get("SecondaryCaption") };
    readonly TextBlock cost = new() { Style = Styles.Get("SecondaryCaption"), HorizontalAlignment = HorizontalAlignment.Right };
    readonly Button stop = new() { Content = "Stop", HorizontalAlignment = HorizontalAlignment.Center, MinWidth = 120 };

    public FixingView(string pdf, Action cancel)
    {
        stop.Click += (_, _) => cancel();
        stop.KeyboardAccelerators.Add(new KeyboardAccelerator { Key = VirtualKey.Escape });
        AutomationProperties.SetName(bar, "Fixing with AI");
        var card = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                title,
                bar,
                new Grid { Children = { pages, remaining } },
                new Border { Style = Styles.Get("Divider"), Margin = new Thickness(0, 4, 0, 4) },
                new Grid { Children = { found, cost } },
            },
        };
        Children.Add(Ui.Column(
            new Cover(pdf, 150),
            Ui.FileTitle(pdf),
            new Border { Style = Styles.Get("Card"), Child = card, Width = 400 },
            new StackPanel
            {
                Spacing = 8,
                Children = { stop, new TextBlock { Text = "Pages that are done are saved, even if you close Barg.", Style = Styles.Get("SecondaryCaption"), HorizontalAlignment = HorizontalAlignment.Center } },
            }));
    }

    public void Update(FixRun run)
    {
        var progress = run.Progress ?? new AIProgress(1);
        title.Text = $"Fixing with {run.Service.Model.Name}";
        bar.Value = (double)progress.PagesDone / Math.Max(1, progress.PageCount);
        pages.Text = run.IsStopping ? "Stopping…" : progress.PagesDone == 0 ? "Waiting for the first pages…" : $"{progress.PagesDone:N0} of {progress.PageCount:N0} pages";
        remaining.Text = run.IsStopping ? "" : BargCore.Run.Remaining(progress.PagesDone, progress.PageCount, DateTime.UtcNow - run.Started) ?? "";
        found.Text = $"{Count(progress.Fixes, "fix", "fixes")}, {Count(progress.Suggestions, "suggestion", "suggestions")}";
        cost.Text = run.Service.Model.Cost(progress.Usage) is { } dollars ? $"Cost so far: {AIEstimate.ActualCostText(dollars)}" : "";
        stop.IsEnabled = !run.IsStopping;
    }

    internal static string Count(int n, string one, string many) => $"{n:N0} {(n == 1 ? one : many)}";
}

/// After: every change, with its place in the line. Undo the ones in the book, accept the ones that aren't.
sealed partial class FixReviewView : Grid
{
    readonly Conversion conversion;
    readonly TextBlock summary = Ui.Text("", "SecondaryBody");
    readonly InfoBar missed = new() { Severity = InfoBarSeverity.Warning, IsClosable = false };
    readonly SelectorBar tabs = new();
    readonly SelectorBarItem fixesTab = new(), suggestionsTab = new();
    readonly TextBlock explanation = Ui.Text("", "SecondaryBody");
    readonly ListView list = new()
    {
        SelectionMode = ListViewSelectionMode.None,
        // A list of hundreds of changes only makes the rows on screen; each is filled as it appears.
        ItemTemplate = (DataTemplate)XamlReader.Load("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <ContentControl HorizontalContentAlignment="Stretch" IsTabStop="False"/>
            </DataTemplate>
            """),
    };
    readonly ContentControl empty = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly Button undoAll = new(), again = new();
    Fixes fixes;
    List<object> shown = [];  // change ids: what's in a row is looked up, since it changes

    /// `prepareFix` asks before a run: for the whole book again, or only the pages that weren't checked.
    public FixReviewView(Conversion conversion, Fixes fixes, Action<bool> prepareFix)
    {
        this.conversion = conversion;
        this.fixes = fixes;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition());
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var title = new TextBlock { Text = "AI Fixes", Style = Styles.Get("SubtitleTextBlockStyle") };
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        again.Click += (_, _) =>
        {
            if (this.fixes.Service is { } service) conversion.Fix(service, onlyUnchecked: true);
            else prepareFix(true);
        };
        missed.ActionButton = again;
        tabs.Items.Add(fixesTab);
        tabs.Items.Add(suggestionsTab);
        tabs.SelectedItem = fixesTab;
        tabs.SelectionChanged += (_, _) => ShowTab();
        Children.Add(new StackPanel
        {
            Spacing = 8,
            Padding = new Thickness(24, 16, 24, 8),
            Children = { new StackPanel { Spacing = 2, Children = { title, summary } }, missed, tabs, explanation },
        });

        list.ItemContainerStyle = Styles.Get("ChangeRowContainer");
        list.ContainerContentChanging += (_, e) =>
        {
            if (e.InRecycleQueue || e.ItemContainer.ContentTemplateRoot is not ContentControl slot || e.Item is not int id) return;
            if (slot.Content is not ChangeRow row) slot.Content = row = new ChangeRow(conversion.SetApplied);
            row.Show(this.fixes.Review, id);
            e.Handled = true;
        };
        Grid.SetRow(list, 1);
        Grid.SetRow(empty, 1);
        Children.Add(list);
        Children.Add(empty);

        undoAll.Click += (_, _) =>
        {
            if (this.fixes.Review.Applied > 0) conversion.UndoAllFixes();
            else conversion.PutBackFixes();
        };
        var run = new Button { Content = "Run Again…" };
        run.Click += (_, _) => prepareFix(false);
        var done = new Button { Content = "Done", Style = Styles.Get("AccentButtonStyle"), MinWidth = 96 };
        done.Click += (_, _) => conversion.ReviewFixes(false);
        var saved = new TextBlock { Text = "Your review is saved as you go.", Style = Styles.Get("SecondaryCaption"), VerticalAlignment = VerticalAlignment.Center };
        var bar = new Border
        {
            Style = Styles.Get("BottomBar"),
            Child = new Grid
            {
                Children =
                {
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { undoAll, run } },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, HorizontalAlignment = HorizontalAlignment.Right, Children = { saved, done } },
                },
            },
        };
        Grid.SetRow(bar, 2);
        Children.Add(bar);
        Update(fixes);
        ShowTab();
    }

    /// After every decision: the rows on screen stay where they are.
    public void Update(Fixes latest)
    {
        fixes = latest;
        int applied = fixes.Review.Applied, supported = fixes.Review.Changes.Count(c => c.IsSupported);
        string cost = fixes.Cost is { } dollars ? $" for {AIEstimate.ActualCostText(dollars)}" : "";
        summary.Text = $"{FixingView.Count(applied, "change", "changes")} in your book. Checked by {fixes.Model}{cost}.";
        missed.IsOpen = fixes.Unchecked.Count > 0;
        missed.Title = $"{FixingView.Count(fixes.Unchecked.Count, "page wasn’t", "pages weren’t")} checked.";
        missed.Message = fixes.Problem?.Message ?? (fixes.Service is null ? "The last run ended before they were done." : "You stopped before they were done.");
        again.Content = fixes.Service is null ? "Check Them…" : "Try Again";
        fixesTab.Text = $"Fixes ({supported:N0})";
        suggestionsTab.Text = $"Suggestions ({fixes.Review.Changes.Count - supported:N0})";
        undoAll.Content = applied > 0 ? "Undo All" : "Put Back Fixes";
        undoAll.Visibility = supported > 0 || applied > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (list.ItemsPanelRoot is null) return;
        foreach (var container in list.ItemsPanelRoot.Children.OfType<ListViewItem>())
            if (container.ContentTemplateRoot is ContentControl { Content: ChangeRow row } && list.ItemFromContainer(container) is int id) row.Show(fixes.Review, id);
    }

    void ShowTab()
    {
        bool isFixes = tabs.SelectedItem != suggestionsTab;
        explanation.Text = isFixes
            ? "The page images support these, so they’re in your book. Undo any that look wrong."
            : "These aren’t in your book. Barg couldn’t confirm them against the page images, so check each one before you accept it.";
        shown = fixes.Review.Changes.Where(c => c.IsSupported == isFixes).OrderBy(c => c.Page).ThenBy(c => c.Id).Select(c => (object)c.Id).ToList();
        list.ItemsSource = shown;
        list.Visibility = shown.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        empty.Visibility = shown.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        if (shown.Count == 0)
            empty.Content = Ui.Prompt(new FontIcon { Glyph = "\uE930", FontSize = 32, Style = Styles.Get("SecondaryIcon") }, isFixes ? "No Fixes" : "No Suggestions",
                                      isFixes ? "The AI found nothing that the page images support changing." : "Every change the AI proposed was confirmed by the page images.");
    }
}

/// One change: the page, the line with the old word struck out beside the new one, and its button.
sealed partial class ChangeRow : Grid
{
    readonly TextBlock page = new();
    readonly FontIcon stateIcon = new() { FontSize = 12 };
    readonly TextBlock state = new();
    // Code can't give a Run a colour that follows the theme: before, old, space, new (in the book), new (not), after.
    readonly TextBlock line = (TextBlock)XamlReader.Load("""
        <TextBlock xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xml:space="preserve"
                   FontSize="16" LineHeight="28" TextWrapping="Wrap" FlowDirection="RightToLeft" VerticalAlignment="Center"
                   Foreground="{ThemeResource TextFillColorSecondaryBrush}"><Run/><Run TextDecorations="Strikethrough" Foreground="{ThemeResource SystemFillColorCriticalBrush}"/><Run/><Run FontWeight="Bold" Foreground="{ThemeResource SystemFillColorSuccessBrush}"/><Run FontWeight="Bold" Foreground="{ThemeResource SystemFillColorCautionBrush}"/><Run/></TextBlock>
        """);
    readonly Button toggle = new() { MinWidth = 88, VerticalAlignment = VerticalAlignment.Center };
    AIChange? change;

    public ChangeRow(Action<bool, int> setApplied)
    {
        ColumnSpacing = 16;
        Padding = new Thickness(0, 8, 0, 8);
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(124) });
        ColumnDefinitions.Add(new ColumnDefinition());
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.FontFamily = Ui.PersianFont;
        Grid.SetColumn(line, 1);
        Grid.SetColumn(toggle, 2);
        Children.Add(new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { page, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { stateIcon, state } } },
        });
        Children.Add(line);
        Children.Add(toggle);
        toggle.Click += (_, _) => { if (change is { } c) setApplied(!c.IsApplied, c.Id); };
    }

    public void Show(AIReview review, int id)
    {
        var c = review.Changes[id];
        var context = review.Context(c);
        change = c;
        page.Text = $"Page {c.Page + 1:N0}";
        (stateIcon.Glyph, stateIcon.Style) = (c.IsApplied ? "\uEC61" : "\uEA3A", Styles.Get(c.IsApplied ? "SuccessIcon" : "SecondaryIcon"));
        (state.Text, state.Style) = (c.IsApplied ? "In your book" : c.IsSupported ? "Undone" : "Not in your book", Styles.Get(c.IsApplied ? "SuccessCaption" : "SecondaryCaption"));
        toggle.Content = c.IsApplied ? "Undo" : c.IsSupported ? "Put Back" : "Accept";
        AutomationProperties.SetName(toggle, $"{toggle.Content}, page {c.Page + 1}: {c.Old}, changed to {c.New}");

        string[] texts = [context.Before, c.Old, " ", c.IsApplied ? c.New : "", c.IsApplied ? "" : c.New, context.After];
        for (int i = 0; i < texts.Length; i++) ((Run)line.Inlines[i]).Text = texts[i];
    }
}

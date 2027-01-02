using System.Runtime.InteropServices.WindowsRuntime;
using BargCore;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Storage.Streams;
using Windows.System;

namespace Barg;

static class Ui
{
    /// Persian text: Segoe UI Variable for Latin, Segoe UI for Arabic script, right to left.
    public static readonly FontFamily PersianFont = new("Segoe UI Variable Text, Segoe UI");

    public static TextBlock Text(string text, string style = "BodyTextBlockStyle") =>
        new() { Text = text, Style = Styles.Get(style), TextWrapping = TextWrapping.Wrap };

    /// An empty state: icon, title, description and actions, centred.
    public static StackPanel Prompt(UIElement icon, string title, object description, UIElement? actions = null)
    {
        var panel = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 520 };
        panel.Children.Add(new Border { Child = icon, Margin = new Thickness(0, 0, 0, 8) });
        panel.Children.Add(new TextBlock { Text = title, Style = Styles.Get("SubtitleTextBlockStyle"), TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(description as UIElement ?? new TextBlock
        {
            Text = (string)description,
            Style = Styles.Get("SecondaryBody"),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        });
        if (actions is FrameworkElement element)
        {
            element.HorizontalAlignment = HorizontalAlignment.Center;
            element.Margin = new Thickness(0, 12, 0, 0);
            panel.Children.Add(element);
        }
        return panel;
    }

    /// The main action takes the keyboard focus, so Enter does it (Windows has no default button outside dialogs).
    public static void FocusWhenLoaded(Control control) => control.Loaded += (_, _) => control.Focus(FocusState.Programmatic);

    /// The PDF's name over its progress.
    public static TextBlock FileTitle(string pdf) => new()
    {
        Text = System.IO.Path.GetFileNameWithoutExtension(pdf),
        Style = Styles.Get("SubtitleTextBlockStyle"),
        TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        MaxLines = 2,
        MaxWidth = 400,
    };

    /// A centred column that scrolls only when the window is too short for it.
    public static ScrollViewer Column(params UIElement[] children)
    {
        var panel = new StackPanel { Spacing = 20, Padding = new Thickness(24), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        foreach (var child in children) panel.Children.Add(child);
        return new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    public static string Bytes(long bytes) => bytes >= 1_000_000 ? $"{bytes / 1e6:0.0} MB" : $"{bytes / 1e3:0} KB";

    public static string Duration(TimeSpan duration) =>
        duration.TotalSeconds < 60 ? $"{Math.Max(1, (int)Math.Round(duration.TotalSeconds))} sec" : $"{(int)duration.TotalMinutes} min {duration.Seconds} sec";
}

/// The window's drop target: a dashed outline that turns solid and tinted while a PDF is over it.
sealed partial class DropWell : Grid
{
    readonly Rectangle outline = new();
    readonly ContentPresenter prompt = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    public DropWell(UIElement content, bool targeted)
    {
        Margin = new Thickness(24);
        RowDefinitions.Add(new RowDefinition());
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRowSpan(outline, 2);
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(16),
            Children =
            {
                new FontIcon { Glyph = "", FontSize = 12, Style = Styles.Get("SecondaryIcon") },
                new TextBlock { Text = "Books are converted on this PC. Nothing is uploaded unless you choose Fix with AI.", Style = Styles.Get("SecondaryCaption") },
            },
        };
        Grid.SetRow(footer, 1);
        prompt.Padding = new Thickness(24, 16, 24, 8);
        Children.Add(outline);
        Children.Add(new ScrollViewer { Content = prompt, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Center });
        Children.Add(footer);
        Prompt = content;
        Targeted = targeted;
    }

    public UIElement Prompt { set => prompt.Content = value; }

    public bool Targeted { set => outline.Style = Styles.Get(value ? "DropWellTargeted" : "DropWell"); }
}

/// The empty window: the drop well, and below it the books whose AI changes can still be reviewed.
sealed partial class IdleView : Grid
{
    const double RowHeight = 56;
    /// Below this height, two and a half rows would push the button out of the drop well.
    const double RoomyHeight = 520;

    readonly Action<SavedReview.Summary> resume, remove;
    readonly StackPanel rows = new();
    readonly ScrollViewer list;
    readonly StackPanel section;
    IReadOnlyList<SavedReview.Summary> shown = [];

    public DropWell Well { get; }

    public IdleView(UIElement prompt, Action<SavedReview.Summary> resume, Action<SavedReview.Summary> remove)
    {
        (this.resume, this.remove) = (resume, remove);
        RowDefinitions.Add(new RowDefinition());
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Well = new DropWell(prompt, targeted: false);
        list = new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var title = new TextBlock { Text = "AI Reviews", Style = Styles.Get("BodyStrongTextBlockStyle") };
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        section = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(24, 0, 24, 24),
            Visibility = Visibility.Collapsed,
            Children = { title, new Border { Style = Styles.Get("Card"), Padding = new Thickness(0), Child = list } },
        };
        Grid.SetRow(section, 1);
        Children.Add(Well);
        Children.Add(section);
        SizeChanged += (_, _) => FitList();
    }

    void FitList()
    {
        int rowsShown = ActualHeight < RoomyHeight ? 1 : 2;
        // Half a row more shows that the list goes on.
        list.MaxHeight = shown.Count > rowsShown ? RowHeight * (rowsShown + 0.5) : double.PositiveInfinity;
    }

    public void Update(IReadOnlyList<SavedReview.Summary> reviews)
    {
        if (ReferenceEquals(reviews, shown)) return;
        shown = reviews;
        rows.Children.Clear();
        foreach (var review in reviews)
        {
            if (rows.Children.Count > 0) rows.Children.Add(new Border { Style = Styles.Get("Divider") });
            rows.Children.Add(Row(review));
        }
        FitList();
        section.Visibility = reviews.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    Grid Row(SavedReview.Summary review)
    {
        string status = $"{FixingView.Count(review.Fixes, "fix", "fixes")}, {FixingView.Count(review.Suggestions, "suggestion", "suggestions")}";
        if (review.Unchecked > 0) status += $". {review.Unchecked:N0} of {review.PageCount:N0} pages aren’t checked yet.";
        var go = new Button { Content = "Continue", VerticalAlignment = VerticalAlignment.Center };
        go.Click += (_, _) => resume(review);
        AutomationProperties.SetName(go, $"Continue the review of {review.Title}");
        var bin = new Button { Content = new FontIcon { Glyph = "\uE74D", FontSize = 16 }, Style = Styles.Get("TitleBarButton"), VerticalAlignment = VerticalAlignment.Center };
        bin.Click += (_, _) => remove(review);
        AutomationProperties.SetName(bin, $"Remove the review of {review.Title}");
        ToolTipService.SetToolTip(bin, "Remove this review. The EPUB stays.");
        Grid.SetColumn(go, 1);
        Grid.SetColumn(bin, 2);
        return new Grid
        {
            Height = RowHeight,
            Padding = new Thickness(16, 0, 8, 0),
            ColumnSpacing = 8,
            ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = GridLength.Auto } },
            Children =
            {
                new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Text = review.Title, FontFamily = Ui.PersianFont, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = status, Style = Styles.Get("SecondaryCaption"), TextTrimming = TextTrimming.CharacterEllipsis },
                    },
                },
                go,
                bin,
            },
        };
    }
}

/// The PDF's first page as a book cover; a document icon while it renders or if it can't be read.
sealed partial class Cover : Grid
{
    public Cover(string pdf, double height)
    {
        Height = height;
        HorizontalAlignment = HorizontalAlignment.Center;
        var placeholder = new FontIcon { Glyph = "", FontSize = height / 2, Style = Styles.Get("TertiaryIcon") };
        Children.Add(placeholder);
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Load(pdf, placeholder);
    }

    async void Load(string pdf, FontIcon placeholder)
    {
        try
        {
            // 72 dpi is enough for a cover a few hundred pixels tall, even at 200% scaling.
            byte[] png = await Task.Run(() =>
            {
                using var source = new PdfSource(pdf);
                return source.Png(0, 72);
            });
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(png.AsBuffer());
            stream.Seek(0);
            var image = new BitmapImage();
            await image.SetSourceAsync(stream);
            Children.Remove(placeholder);
            Children.Add(new Border
            {
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                Style = Styles.Get("Card"),
                Padding = new Thickness(0),
                Child = new Image { Source = image, Stretch = Stretch.Uniform },
            });
        }
        catch (Exception e) when (e is PdfException or IOException or UnauthorizedAccessException or OutOfMemoryException) { }  // the icon stays
    }
}

/// Setting up a reading model: the choice between the models, side by side with the same facts for
/// each, then the chosen one's licence and one button that downloads it. The same content and order
/// as the Mac's setup screen. Nothing is downloaded until the licence is accepted.
sealed partial class SetupView : Grid
{
    sealed class Option
    {
        public required ModelSetup Setup;
        public required Border Card;
        public required RadioButton Radio;
        public required Border Installed;
    }

    readonly IReadOnlyDictionary<ReadingModel, ModelSetup> setups;
    readonly AppSettings settings;
    readonly Action chosen;
    readonly Dictionary<ReadingModel, Option> options = [];
    readonly Grid choices = new() { ColumnSpacing = 12, RowSpacing = 12 };
    readonly TextBlock title = new() { Style = Styles.Get("TitleTextBlockStyle") };
    // The tick belongs to this page: switching models clears it, and a new page (damaged files
    // found at launch, a model removed in Settings) starts without it. Nothing remembers it.
    readonly CheckBox accept = new() { MinWidth = 0 };
    readonly TextBlock acceptText = new() { TextWrapping = TextWrapping.Wrap };
    readonly TextBlock terms = new() { Style = Styles.Get("SecondaryCaption"), TextWrapping = TextWrapping.Wrap };
    readonly Button download = new() { Style = Styles.Get("AccentButtonStyle"), MinWidth = 120 };
    readonly ProgressBar progress = new() { Maximum = 1, MinWidth = 160, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock progressText = new() { Style = Styles.Get("SecondaryBody"), VerticalAlignment = VerticalAlignment.Center };
    readonly StackPanel downloading;
    readonly FontIcon statusIcon = new() { FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock statusText = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, IsTextSelectionEnabled = true };
    readonly StackPanel message;
    ReadingModel selected, followed;  // followed: the Settings choice last seen, to follow changes made there
    bool twoColumns;

    /// `chosen` runs when the user picks a model that is already on this PC.
    public SetupView(IReadOnlyDictionary<ReadingModel, ModelSetup> setups, AppSettings settings, Action chosen)
    {
        this.setups = setups;
        this.settings = settings;
        this.chosen = chosen;
        selected = followed = settings.Reader;
        RowDefinitions.Add(new RowDefinition());
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var icon = new Image { Source = new BitmapImage(new Uri(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Barg.png"))), Width = 72, Height = 72 };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        var intro = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 4,
            Children = { title, Ui.Text("Barg reads your Persian books with an OCR model that runs on this PC. Models aren’t part of the app: choose one and Barg downloads it once. Your books stay on this PC unless you choose to fix them with AI.", "SecondaryBody") },
        };
        Grid.SetColumn(intro, 1);
        var welcome = new Grid
        {
            ColumnSpacing = 16,
            Margin = new Thickness(0, 0, 0, 20),
            ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition() },
            Children = { icon, intro },
        };

        // Bina first: it is the default, and the order matches Settings.
        foreach (var model in Enum.GetValues<ReadingModel>()) options[model] = MakeOption(setups[model]);
        choices.SizeChanged += (_, e) => Arrange(e.NewSize.Width >= 600);
        Arrange(true);

        accept.Checked += (_, _) => Update();
        accept.Unchecked += (_, _) => Update();
        var form = new StackPanel
        {
            Spacing = 12,
            Padding = new Thickness(32, 24, 32, 24),
            MaxWidth = 680,
            Children =
            {
                welcome,
                Section("Choose a Reading Model"),
                choices,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children =
                    {
                        new FontIcon { Glyph = "", FontSize = 14, Style = Styles.Get("SecondaryIcon"), VerticalAlignment = VerticalAlignment.Center },
                        Ui.Text("Each can work better on different books. You can download the other one later in Settings and try both.", "SecondaryCaption"),
                    },
                },
            },
        };
        Children.Add(new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        AutomationProperties.SetName(progress, "Downloading the reading model");
        downloading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { progress, progressText } };
        message = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { statusIcon, statusText } };
        accept.Content = acceptText;
        download.Click += async (_, _) =>
        {
            var setup = setups[selected];
            settings.Reader = selected;
            settings.Save();
            if (setup.Current is ModelSetup.Phase.Ready) chosen();
            else await setup.Download();  // its Changed event moves the window on
        };
        Grid.SetColumn(download, 1);
        var bar = new Border
        {
            Style = Styles.Get("BottomBar"),
            Child = new Grid
            {
                ColumnSpacing = 16,
                ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
                Children = { new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { downloading, message, accept, terms } }, download },
            },
        };
        Grid.SetRow(bar, 1);
        Children.Add(bar);
        ShowSelected();
    }

    static TextBlock Section(string text)
    {
        var header = new TextBlock { Text = text, Style = Styles.Get("BodyStrongTextBlockStyle"), Margin = new Thickness(0, 8, 0, 0) };
        AutomationProperties.SetHeadingLevel(header, AutomationHeadingLevel.Level2);
        return header;
    }

    static string ShortName(ReadingModel model) => model == ReadingModel.Ketab ? "Ketab" : "Bina";
    // The card name without its file format, as both the setup page and Settings show it.
    internal static string DisplayName(ModelCard card) => card.Name.Replace(" (ONNX)", "");

    static Microsoft.UI.Xaml.Documents.Hyperlink InlineLink(string text, Uri uri)
    {
        var link = new Microsoft.UI.Xaml.Documents.Hyperlink { NavigateUri = uri };
        link.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = text });
        return link;
    }

    /// A model as a selectable card: its name, a one-line summary, and the same rows for each (as on the Mac).
    Option MakeOption(ModelSetup setup)
    {
        var card = setup.Card;
        bool ketab = card.Model == ReadingModel.Ketab;
        // Facts only, the same rows for each: neither model is presented as the better one.
        string summary = ketab ? "A newer model, made for printed Persian books." : "The model Barg launched with, made for Persian scans.";
        (string Label, string Value)[] rows =
        [
            ("Download", Ui.Bytes(card.DownloadSize)),
            ("License", $"{card.LicenseName}, {(card.NeedsAcceptance ? "non-commercial use only" : "free for any use")}"),
        ];

        var facts = new Grid { ColumnSpacing = 12, RowSpacing = 6, ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(72) }, new ColumnDefinition() } };
        foreach (var (label, value) in rows)
        {
            int row = facts.RowDefinitions.Count;
            facts.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var name = Ui.Text(label, "SecondaryCaption");
            var text = Ui.Text(value, "CaptionTextBlockStyle");
            Grid.SetRow(name, row);
            Grid.SetRow(text, row);
            Grid.SetColumn(text, 1);
            facts.Children.Add(name);
            facts.Children.Add(text);
        }

        var installed = new Border
        {
            Style = Styles.Get("Tag"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = Ui.Text("On this PC", "CaptionTextBlockStyle"),
            Visibility = Visibility.Collapsed,
        };
        Grid.SetColumn(installed, 1);
        var heading = new Grid
        {
            ColumnSpacing = 8,
            ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
            Children = { Ui.Text(DisplayName(card), "BodyStrongTextBlockStyle"), installed },
        };
        var radio = new RadioButton
        {
            GroupName = "ReadingModel",
            VerticalAlignment = VerticalAlignment.Top,  // both cards' names on one line, whatever their length
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsChecked = card.Model == selected,
            Content = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    heading,
                    Ui.Text(summary, "SecondaryBody"),
                    new Border { Style = Styles.Get("Divider"), Margin = new Thickness(0, 8, 0, 4) },
                    facts,
                },
            },
        };
        AutomationProperties.SetName(radio, DisplayName(card));
        AutomationProperties.SetHelpText(radio, summary + " " + string.Join(". ", rows.Select(r => $"{r.Label}: {r.Value}")) + ".");
        radio.Checked += (_, _) =>
        {
            selected = card.Model;
            accept.IsChecked = false;  // acceptance is for one licence
            ShowSelected();
        };
        var border = new Border { Style = Styles.Get("OptionCard"), Child = radio };
        border.Tapped += (_, _) => { if (radio.IsEnabled) radio.IsChecked = true; };  // the whole card, padding too
        return new Option { Setup = setup, Card = border, Radio = radio, Installed = installed };
    }

    /// Two columns when they fit, otherwise one above the other.
    void Arrange(bool wide)
    {
        if (wide == twoColumns && choices.Children.Count > 0) return;
        twoColumns = wide;
        choices.Children.Clear();
        choices.ColumnDefinitions.Clear();
        choices.RowDefinitions.Clear();
        int i = 0;
        foreach (var option in options.Values)
        {
            if (wide) choices.ColumnDefinitions.Add(new ColumnDefinition());
            else choices.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(option.Card, wide ? i : 0);
            Grid.SetRow(option.Card, wide ? 0 : i);
            choices.Children.Add(option.Card);
            i++;
        }
    }

    /// The selected model's licence beside the button, and the cards' outlines.
    void ShowSelected()
    {
        var card = setups[selected].Card;
        foreach (var (model, option) in options)
            option.Card.Style = Styles.Get(model == selected ? "OptionCardSelected" : "OptionCard");

        // Under the tick, as on the Mac: what the licence allows, and a link to it.
        acceptText.Text = $"I accept the {card.LicenseName} license";
        terms.Inlines.Clear();
        terms.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = (card.NeedsAcceptance ? "Non-commercial use only." : "Free for any use, as long as its notices are kept.") + " " });
        terms.Inlines.Add(InlineLink("Read the license", card.LicenseUrl));
        Update();
    }

    public void Update()
    {
        // A model chosen in Settings while this page is up becomes the selection here too.
        if (settings.Reader != followed)
        {
            followed = settings.Reader;
            if (selected != followed) options[followed].Radio.IsChecked = true;  // its Checked handler shows it
        }

        bool anyReady = setups.Values.Any(s => s.Current is ModelSetup.Phase.Ready);
        title.Text = anyReady ? "Set Up a Reading Model" : "Welcome to Barg";
        foreach (var option in options.Values)
            option.Installed.Visibility = option.Setup.Current is ModelSetup.Phase.Ready ? Visibility.Visible : Visibility.Collapsed;

        var setup = setups[selected];
        var active = setups.Values.FirstOrDefault(s => s.Current is ModelSetup.Phase.Downloading) ?? setup;
        var phase = active.Current;
        bool isDownloading = phase is ModelSetup.Phase.Downloading;
        foreach (var option in options.Values) option.Radio.IsEnabled = !isDownloading;
        accept.IsEnabled = !isDownloading;
        bool ready = setup.Current is ModelSetup.Phase.Ready;
        // Every download waits for the tick. A retry after a failure on this page keeps it.
        download.IsEnabled = !isDownloading && setup.Current is not ModelSetup.Phase.Checking
                             && (ready || accept.IsChecked == true);
        string name = ShortName(selected);
        // The button stays in place while downloading, so the bar keeps its layout.
        string size = Ui.Bytes(setup.Card.DownloadSize);
        download.Content = isDownloading ? $"Downloading {ShortName(active.Card.Model)}…" : setup.Current switch
        {
            ModelSetup.Phase.Ready => $"Use {name}",
            ModelSetup.Phase.Failed or ModelSetup.Phase.NeedsDownload { Damaged: true } => $"Download {name} Again ({size})",
            _ => $"Download {name} ({size})",
        };

        // The bar's left side: progress or a problem, and the selected model's licence.
        bool problem = phase is ModelSetup.Phase.Failed or ModelSetup.Phase.NeedsDownload { Damaged: true };
        downloading.Visibility = isDownloading ? Visibility.Visible : Visibility.Collapsed;
        message.Visibility = problem && !isDownloading ? Visibility.Visible : Visibility.Collapsed;
        accept.Visibility = terms.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;  // a model on this PC isn't downloaded
        switch (phase)
        {
            case ModelSetup.Phase.Downloading { Fraction: var fraction }:
                long total = active.Card.DownloadSize;
                progress.Value = fraction;
                progressText.Text = $"{Ui.Bytes((long)(fraction * total))} of {Ui.Bytes(total)}";
                break;
            case ModelSetup.Phase.NeedsDownload { Damaged: true }:
                Status("", "CautionIcon", "The model files on this PC didn’t pass their check.", "BodyTextBlockStyle");
                break;
            case ModelSetup.Phase.Failed { Message: var error }:
                Status("", "CriticalIcon", error, "BodyTextBlockStyle");
                break;
        }
    }

    void Status(string glyph, string iconStyle, string text, string textStyle)
    {
        statusIcon.Glyph = glyph;
        statusIcon.Style = Styles.Get(iconStyle);
        statusText.Text = text;
        statusText.Style = Styles.Get(textStyle);
    }
}

/// The book being converted and its steps, each with a check, a spinner or an empty circle.
sealed partial class RunningView : Grid
{
    sealed class StepRow
    {
        public readonly Grid View = new() { ColumnSpacing = 10, ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(20) }, new ColumnDefinition() } };
        public readonly FontIcon Done = new() { Glyph = "", FontSize = 16, Style = Styles.Get("SuccessIcon") };
        public readonly ProgressRing Working = new() { Width = 16, Height = 16, IsActive = true };
        public readonly FontIcon Waiting = new() { Glyph = "", FontSize = 16, Style = Styles.Get("TertiaryIcon") };
        public readonly TextBlock Title = new();
        public readonly ProgressBar Progress = new() { Maximum = 1 };
        public readonly TextBlock Detail = new() { Style = Styles.Get("SecondaryCaption") };
        public readonly TextBlock Remaining = new() { Style = Styles.Get("SecondaryCaption"), HorizontalAlignment = HorizontalAlignment.Right };
        public readonly StackPanel Current;

        public StepRow(string title)
        {
            Title.Text = title;
            var icons = new Grid { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0), Children = { Done, Working, Waiting } };
            Current = new StackPanel { Spacing = 6, Children = { Progress, new Grid { Children = { Detail, Remaining } } } };
            var text = new StackPanel { Spacing = 6, Children = { Title, Current } };
            Grid.SetColumn(text, 1);
            View.Children.Add(icons);
            View.Children.Add(text);
        }
    }

    readonly Dictionary<RunStep, StepRow> rows = [];

    public RunningView(Run run, Action cancel)
    {
        var steps = new StackPanel { Spacing = 14 };
        foreach (var step in run.Steps)
        {
            rows[step] = new StepRow(step switch
            {
                RunStep.Reading => "Reading pages",
                RunStep.Spelling => "Checking spelling",
                _ => "Writing the EPUB",
            });
            steps.Children.Add(rows[step].View);
        }
        var cancelButton = new Button { Content = "Cancel", HorizontalAlignment = HorizontalAlignment.Center, MinWidth = 120 };
        cancelButton.Click += (_, _) => cancel();
        cancelButton.KeyboardAccelerators.Add(new KeyboardAccelerator { Key = VirtualKey.Escape });
        Children.Add(Ui.Column(
            new Cover(run.Pdf, 150),
            Ui.FileTitle(run.Pdf),
            new Border { Style = Styles.Get("Card"), Child = steps, Width = 400 },
            cancelButton));
    }

    public void Update(Run run)
    {
        var (text, fraction, remaining) = run.Detail(DateTime.UtcNow);
        foreach (var (step, row) in rows)
        {
            bool done = step < run.Step, current = step == run.Step;
            row.Done.Visibility = done ? Visibility.Visible : Visibility.Collapsed;
            row.Working.Visibility = current ? Visibility.Visible : Visibility.Collapsed;
            row.Waiting.Visibility = !done && !current ? Visibility.Visible : Visibility.Collapsed;
            row.Title.Style = Styles.Get(step > run.Step ? "SecondaryBody" : "BodyTextBlockStyle");
            row.Current.Visibility = current ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(row.View, $"{row.Title.Text}, {(done ? "done" : current ? "in progress" : "waiting")}");
            if (!current) continue;
            // Indeterminate when the stage has no count, so the row keeps its height.
            row.Progress.IsIndeterminate = fraction is null;
            row.Progress.Value = fraction ?? 0;
            row.Detail.Text = text;
            row.Remaining.Text = remaining ?? "";
        }
    }
}

/// The finished book: cover, title, counts and actions beside its table of contents.
sealed partial class ResultView : Grid
{
    public ResultView(Conversion.Phase.Finished finished, Action<string> open, Action<string> showInExplorer,
                      Action<Conversion.Phase.Finished> saveAs, Action fixWithAI, bool hasFixes, Action convertAnother)
    {
        var result = finished.Result;
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(320) });
        ColumnDefinitions.Add(new ColumnDefinition());

        var title = new TextBlock
        {
            Text = result.Title,
            Style = Styles.Get("SubtitleTextBlockStyle"),
            FontFamily = Ui.PersianFont,
            FlowDirection = FlowDirection.RightToLeft,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 3,
        };
        var saved = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                new FontIcon { Glyph = "", FontSize = 14, Style = Styles.Get("SuccessIcon") },
                new TextBlock { Text = $"Saved as {System.IO.Path.GetFileName(result.Output)}", Style = Styles.Get("SecondaryBody"), TextTrimming = TextTrimming.CharacterEllipsis },
            },
        };

        var stats = new Grid { ColumnSpacing = 24, RowSpacing = 12, HorizontalAlignment = HorizontalAlignment.Center };
        stats.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        stats.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        stats.RowDefinitions.Add(new RowDefinition());
        stats.RowDefinitions.Add(new RowDefinition());
        (int Value, string Label)[] counts = [(result.Pages.Count, "Pages"), (result.HeadingCount, "Headings"), (result.NoteCount, "Footnotes"), (result.Corrections.Count, "Spelling Fixes")];
        for (int i = 0; i < counts.Length; i++)
        {
            var stat = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock { Text = counts[i].Value.ToString("N0"), Style = Styles.Get("SubtitleTextBlockStyle"), HorizontalAlignment = HorizontalAlignment.Center },
                    new TextBlock { Text = counts[i].Label, Style = Styles.Get("SecondaryCaption"), HorizontalAlignment = HorizontalAlignment.Center },
                },
            };
            AutomationProperties.SetName(stat, $"{counts[i].Value} {counts[i].Label}");
            Grid.SetRow(stat, i / 2);
            Grid.SetColumn(stat, i % 2);
            stats.Children.Add(stat);
        }

        var openButton = new Button { Content = "Open EPUB", Style = Styles.Get("AccentButtonStyle"), HorizontalAlignment = HorizontalAlignment.Stretch };
        openButton.Click += (_, _) => open(result.Output);
        Ui.FocusWhenLoaded(openButton);
        var explorer = new Button { Content = "Show in Explorer", HorizontalAlignment = HorizontalAlignment.Stretch };
        explorer.Click += (_, _) => showInExplorer(result.Output);
        var save = new Button { Content = "Save As…", HorizontalAlignment = HorizontalAlignment.Stretch };
        save.Click += (_, _) => saveAs(finished);
        ToolTipService.SetToolTip(save, "Save the book as plain text or Markdown too.");
        var fix = new Button { Content = hasFixes ? "Review AI Fixes…" : "Fix with AI…", HorizontalAlignment = HorizontalAlignment.Stretch };
        fix.Click += (_, _) => fixWithAI();
        ToolTipService.SetToolTip(fix, "Correct misread words with an AI service you choose.");
        var another = new Button { Content = "Convert Another…", HorizontalAlignment = HorizontalAlignment.Stretch };
        another.Click += (_, _) => convertAnother();
        // One button a row: side by side, "Convert Another…" was cut off in 272 px. The cover is
        // small enough for the column to fit the window's default height with a one-line title.
        var actions = new StackPanel
        {
            Spacing = 8,
            Width = 272,
            Children =
            {
                openButton,
                explorer,
                save,
                fix,
                another,
                new TextBlock { Text = $"Converted in {Ui.Duration(finished.Duration)}", Style = Styles.Get("SecondaryCaption"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) },
            },
        };

        Children.Add(Ui.Column(new Cover(finished.Pdf, 100), new StackPanel { Spacing = 6, Children = { title, saved } }, stats, actions));
        var contents = Contents(result.Blocks);
        Grid.SetColumn(contents, 1);
        Children.Add(contents);
    }

    static Border Contents(List<Block> blocks)
    {
        var headings = blocks.Where(b => b.Kind == BlockKind.Heading).ToList();
        var pane = new Border { Style = Styles.Get("ContentsPane") };
        if (headings.Count == 0)
        {
            pane.Child = Ui.Prompt(new FontIcon { Glyph = "", FontSize = 32, Style = Styles.Get("SecondaryIcon") },
                                   "No Headings Found", "The book is one long chapter.");
            return pane;
        }
        var list = new ListView { SelectionMode = ListViewSelectionMode.None, FlowDirection = FlowDirection.RightToLeft };
        foreach (var heading in headings)
        {
            list.Items.Add(new TextBlock
            {
                Text = heading.PlainText,
                FontFamily = Ui.PersianFont,
                Style = Styles.Get(heading.Level == 1 ? "BodyStrongTextBlockStyle" : "BodyTextBlockStyle"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness((heading.Level - 1) * 16, 6, 0, 6),  // the leading edge, on the right
            });
        }
        var grid = new Grid { RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition() } };
        var header = new TextBlock { Text = "Contents", Style = Styles.Get("BodyStrongTextBlockStyle"), Margin = new Thickness(16, 16, 16, 8) };
        AutomationProperties.SetHeadingLevel(header, AutomationHeadingLevel.Level2);
        Grid.SetRow(list, 1);
        grid.Children.Add(header);
        grid.Children.Add(list);
        pane.Child = grid;
        return pane;
    }
}

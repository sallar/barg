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
                new TextBlock { Text = "Books are converted on this PC and never uploaded.", Style = Styles.Get("SecondaryCaption") },
            },
        };
        Grid.SetRow(footer, 1);
        prompt.Padding = new Thickness(24);
        Children.Add(outline);
        Children.Add(new ScrollViewer { Content = prompt, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Center });
        Children.Add(footer);
        Prompt = content;
        Targeted = targeted;
    }

    public UIElement Prompt { set => prompt.Content = value; }

    public bool Targeted { set => outline.Style = Styles.Get(value ? "DropWellTargeted" : "DropWell"); }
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
        catch (Exception e) when (e is PdfException or IOException or UnauthorizedAccessException) { }  // the icon stays
    }
}

/// First run: what will be downloaded, from whom, and under which licence. Nothing is
/// downloaded until the user accepts the licence.
sealed partial class SetupView : Grid
{
    readonly ModelSetup setup;
    readonly CheckBox accept = new() { Content = $"I accept the model’s license, {ModelStore.LicenseName}" };
    readonly Button download = new() { Style = Styles.Get("AccentButtonStyle"), MinWidth = 120 };
    readonly ProgressBar progress = new() { Maximum = 1, MinWidth = 160, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock progressText = new() { Style = Styles.Get("SecondaryBody"), VerticalAlignment = VerticalAlignment.Center };
    readonly StackPanel downloading;
    readonly FontIcon statusIcon = new() { FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock statusText = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, IsTextSelectionEnabled = true };
    readonly StackPanel message;

    public SetupView(ModelSetup setup)
    {
        this.setup = setup;
        RowDefinitions.Add(new RowDefinition());
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var icon = new Image { Source = new BitmapImage(new Uri(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Barg.png"))), Width = 72, Height = 72 };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        var welcome = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 16,
            Children =
            {
                icon,
                new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    Spacing = 2,
                    Children =
                    {
                        Ui.Text("Welcome to Barg", "TitleTextBlockStyle"),
                        Ui.Text("Persian PDF books, ready to read as right-to-left EPUBs.", "SecondaryBody"),
                    },
                },
            },
        };

        var details = new Grid { ColumnSpacing = 24, RowSpacing = 12, ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition() } };
        void Row(string label, UIElement value)
        {
            int row = details.RowDefinitions.Count;
            details.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var name = Ui.Text(label);
            Grid.SetRow(name, row);
            Grid.SetRow((FrameworkElement)value, row);
            Grid.SetColumn((FrameworkElement)value, 1);
            details.Children.Add(name);
            details.Children.Add(value);
        }
        static HyperlinkButton Link(string text, Uri uri) => new() { Content = text, NavigateUri = uri, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        Row("Model", Ui.Text(ModelStore.Name, "SecondaryBody"));
        Row("Author", Ui.Text(ModelStore.Author, "SecondaryBody"));
        Row("Size", Ui.Text(Ui.Bytes(ModelStore.DownloadSize), "SecondaryBody"));
        Row("Source", Link($"huggingface.co/{ModelStore.Repository}", ModelStore.ModelUrl));
        Row("License", Link(ModelStore.LicenseName, ModelStore.LicenseUrl));

        accept.Checked += (_, _) => Update();
        accept.Unchecked += (_, _) => Update();
        var form = new StackPanel
        {
            Spacing = 16,
            Padding = new Thickness(32, 24, 32, 24),
            MaxWidth = 640,
            Children =
            {
                welcome,
                Ui.Text("Barg reads Persian text with Bina 0.4 Microscopy, an OCR model made by Reza2kn. The model isn’t part of the app: Barg downloads it once from its author’s Hugging Face page and keeps it on this PC. Your books are converted entirely on this PC and never uploaded.", "SecondaryBody"),
                new TextBlock { Text = "What Will Be Downloaded", Style = Styles.Get("BodyStrongTextBlockStyle"), Margin = new Thickness(0, 8, 0, 0) },
                new Border { Style = Styles.Get("Card"), Child = details },
                accept,
                Ui.Text("The license allows non-commercial use only: you may not sell the model, books made with it, or a service built on it. It also asks you to credit the author.", "SecondaryCaption"),
            },
        };
        Children.Add(new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        AutomationProperties.SetName(progress, "Downloading the reading model");
        downloading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { progress, progressText } };
        message = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { statusIcon, statusText } };
        download.Click += async (_, _) => await setup.Download();
        Grid.SetColumn(download, 1);
        var bar = new Border
        {
            Style = Styles.Get("BottomBar"),
            Child = new Grid
            {
                ColumnSpacing = 16,
                ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
                Children = { downloading, message, download },
            },
        };
        Grid.SetRow(bar, 1);
        Children.Add(bar);
    }

    public void Update()
    {
        var phase = setup.Current;
        bool isDownloading = phase is ModelSetup.Phase.Downloading;
        accept.IsEnabled = !isDownloading;
        download.IsEnabled = accept.IsChecked == true && !isDownloading;
        // The button stays in place while downloading, so the bar keeps its layout.
        download.Content = phase switch
        {
            ModelSetup.Phase.Downloading => "Downloading…",
            ModelSetup.Phase.Failed => "Try Again",
            ModelSetup.Phase.NeedsDownload { Damaged: true } => "Download Again",
            _ => "Download",
        };

        downloading.Visibility = isDownloading ? Visibility.Visible : Visibility.Collapsed;
        message.Visibility = isDownloading ? Visibility.Collapsed : Visibility.Visible;
        switch (phase)
        {
            case ModelSetup.Phase.Downloading { Fraction: var fraction }:
                long total = ModelStore.DownloadSize;
                progress.Value = fraction;
                progressText.Text = $"{Ui.Bytes((long)(fraction * total))} of {Ui.Bytes(total)}";
                break;
            case ModelSetup.Phase.NeedsDownload { Damaged: true }:
                Status("", "CautionIcon", "The model files on this PC didn’t pass their check.", "BodyTextBlockStyle");
                break;
            case ModelSetup.Phase.Failed { Message: var error }:
                Status("", "CriticalIcon", error, "BodyTextBlockStyle");
                break;
            default:
                Status("", "SecondaryIcon", $"Downloads {Ui.Bytes(ModelStore.DownloadSize)} once.", "SecondaryBody");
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
            new TextBlock
            {
                Text = System.IO.Path.GetFileNameWithoutExtension(run.Pdf),
                Style = Styles.Get("SubtitleTextBlockStyle"),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                MaxWidth = 400,
            },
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
    public ResultView(Conversion.Phase.Finished finished, Action<string> open, Action<string> showInExplorer, Action convertAnother)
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
        var another = new Button { Content = "Convert Another…", HorizontalAlignment = HorizontalAlignment.Stretch };
        another.Click += (_, _) => convertAnother();
        // One button a row: side by side, "Convert Another…" was cut off in 272 px. The cover is
        // small enough for the column to fit the window's default height.
        var actions = new StackPanel
        {
            Spacing = 8,
            Width = 272,
            Children =
            {
                openButton,
                explorer,
                another,
                new TextBlock { Text = $"Converted in {Ui.Duration(finished.Duration)}", Style = Styles.Get("SecondaryCaption"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) },
            },
        };

        Children.Add(Ui.Column(new Cover(finished.Pdf, 140), new StackPanel { Spacing = 6, Children = { title, saved } }, stats, actions));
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

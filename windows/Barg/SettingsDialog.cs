using System.Diagnostics;
using System.Reflection;
using BargCore;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Run = Microsoft.UI.Xaml.Documents.Run;

namespace Barg;

/// The spelling check, the reader, the downloaded model, and credits (the Mac app's Settings and Licenses).
sealed partial class SettingsDialog : ContentDialog
{
    readonly ModelSetup setup;
    readonly Conversion conversion;
    readonly TextBlock status = new() { Style = Styles.Get("SecondaryBody") };
    readonly StackPanel modelActions;

    public SettingsDialog(XamlRoot root, AppSettings settings, ModelSetup setup, Conversion conversion)
    {
        this.setup = setup;
        this.conversion = conversion;
        XamlRoot = root;
        Title = "Settings";
        CloseButtonText = "Done";
        DefaultButton = ContentDialogButton.Close;

        var spelling = Toggle("Check spelling",
                              "Words that aren’t in a Persian word list are compared with known words one letter away. A fix is kept only if the page image supports it almost as well, so names and old spellings stay as printed.",
                              settings.CheckSpelling, on => { settings.CheckSpelling = on; settings.Save(); });
        var reader = Toggle("Faster reader",
                            "Reads lines with the smaller 8-bit model. It can be quicker on some PCs, but makes a few more mistakes.",
                            settings.FastReader, on => { settings.FastReader = on; settings.Save(); });

        var check = new Button { Content = "Check Files" };
        check.Click += async (_, _) => await setup.Check();
        var show = new Button { Content = "Show in Explorer" };
        show.Click += (_, _) => Process.Start("explorer.exe", $"\"{setup.Folder}\"");
        var confirm = new Button { Content = "Delete", Style = Styles.Get("AccentButtonStyle") };
        var delete = new Button
        {
            Content = "Delete…",
            Flyout = new Flyout
            {
                Content = new StackPanel
                {
                    Spacing = 12,
                    MaxWidth = 280,
                    Children =
                    {
                        Ui.Text("Delete the reading model?", "BodyStrongTextBlockStyle"),
                        Ui.Text($"Barg will ask before downloading it again ({Ui.Bytes(ModelStore.DownloadSize)}).", "SecondaryBody"),
                        confirm,
                    },
                },
            },
        };
        confirm.Click += (_, _) =>
        {
            delete.Flyout.Hide();
            conversion.ReleaseModels();  // the loaded models hold their files open
            setup.Remove();
            Hide();
        };
        modelActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { check, show, delete } };
        var model = new Border
        {
            Style = Styles.Get("Card"),
            Child = new StackPanel
            {
                Spacing = 8,
                Children = { Ui.Text(ModelStore.Name), status, modelActions },
            },
        };

        Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new StackPanel
            {
                Spacing = 8,
                Width = 460,
                Children =
                {
                    spelling,
                    reader,
                    Header("Reading Model"),
                    model,
                    Header("About"),
                    About(),
                },
            },
        };

        setup.Changed += Update;
        conversion.Changed += Update;
        Closed += (_, _) =>
        {
            setup.Changed -= Update;
            conversion.Changed -= Update;
        };
        Update();
    }

    void Update()
    {
        status.Text = setup.Current switch
        {
            ModelSetup.Phase.Checking => "Checking…",
            ModelSetup.Phase.Ready => "Installed and verified",
            ModelSetup.Phase.Downloading => "Downloading…",
            ModelSetup.Phase.NeedsDownload { Damaged: true } => "Damaged",
            ModelSetup.Phase.NeedsDownload => "Not installed",
            _ => "Error",
        };
        bool enabled = setup.Models is not null && !conversion.IsRunning;
        foreach (var button in modelActions.Children.OfType<Button>()) button.IsEnabled = enabled;
    }

    static TextBlock Header(string text) =>
        new() { Text = text, Style = Styles.Get("BodyStrongTextBlockStyle"), Margin = new Thickness(0, 16, 0, 4) };

    /// A setting card: title and description, with its switch on the trailing edge.
    static Border Toggle(string title, string description, bool isOn, Action<bool> changed)
    {
        var toggle = new ToggleSwitch { IsOn = isOn, OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, title);
        toggle.Toggled += (_, _) => changed(toggle.IsOn);
        Grid.SetColumn(toggle, 1);
        return new Border
        {
            Style = Styles.Get("Card"),
            Child = new Grid
            {
                ColumnSpacing = 16,
                ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
                Children =
                {
                    new StackPanel { Spacing = 2, Children = { Ui.Text(title), Ui.Text(description, "SecondaryCaption") } },
                    toggle,
                },
            },
        };
    }

    /// Credits for the app, the OCR model, the word list and the libraries it ships.
    static StackPanel About()
    {
        string version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "";
        var credits = new StackPanel { Spacing = 12 };
        void Entry(string title, params (string Text, string? Url)[] parts)
        {
            var body = new TextBlock { Style = Styles.Get("SecondaryCaption"), TextWrapping = TextWrapping.Wrap };
            foreach (var (text, url) in parts)
            {
                if (url is null) body.Inlines.Add(new Run { Text = text });
                else body.Inlines.Add(new Hyperlink { NavigateUri = new Uri(url), Inlines = { new Run { Text = text } } });
            }
            credits.Children.Add(new StackPanel { Spacing = 2, Children = { Ui.Text(title, "BodyStrongTextBlockStyle"), body } });
        }
        Entry($"Barg {version}", ("© 2026 Sallar Kaboli. Free and open source under the ", null), ("MIT License", "https://opensource.org/license/mit"), (".", null));
        Entry(ModelStore.Name,
              ("OCR model by ", null), ("Reza2kn", $"https://huggingface.co/{ModelStore.Repository}"), (", licensed ", null),
              ("CC BY-NC 4.0", ModelStore.LicenseUrl.ToString()),
              (": non-commercial use only. Not included with Barg; downloaded from its author’s repository after you accept the license. The model’s metadata names ", null),
              ("OCRia-nano-1", "https://huggingface.co/llamaindex/OCRia-nano-1"), (" as its base, whose license may also apply.", null));
        Entry("wordfreq Persian word list",
              ("Word frequencies from ", null), ("wordfreq", "https://github.com/rspeer/wordfreq"), (" by Robyn Speer, licensed ", null),
              ("CC BY-SA 4.0", "https://creativecommons.org/licenses/by-sa/4.0/"),
              (", built from Wikipedia, OPUS subtitles and other sources. Barg ships its Persian list for the spelling check: the 30,000 words written only in Persian letters, with their frequencies, reformatted as a plain text file.", null));
        Entry("Libraries",
              ("ONNX Runtime", "https://github.com/microsoft/onnxruntime"), (" (MIT), ", null),
              ("PDFium", "https://pdfium.googlesource.com/pdfium/"), (" from ", null), ("pdfium-binaries", "https://github.com/bblanchon/pdfium-binaries"),
              (" (BSD 3-Clause and Apache 2.0), and the ", null), ("Windows App SDK", "https://github.com/microsoft/WindowsAppSDK"), (" (MIT).", null));
        return credits;
    }
}

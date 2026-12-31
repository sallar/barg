using System.Diagnostics;
using BargCore;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.Windows.Storage.Pickers;
using Run = Microsoft.UI.Xaml.Documents.Run;

namespace Barg;

/// The spelling check, the reading model and its files, updates, and credits (the Mac app's Settings and Licenses).
sealed partial class SettingsDialog : ContentDialog
{
    readonly IReadOnlyDictionary<ReadingModel, ModelSetup> setups;
    readonly Conversion conversion;
    readonly AppSettings settings;
    readonly RadioButtons picker = new();  // the section header names it
    readonly ToggleSwitch fastReader;
    readonly Dictionary<ReadingModel, (TextBlock Status, StackPanel Actions, Button Download)> cards = [];

    readonly Button chooseFolder = new() { Content = "Choose Folder…" };
    readonly Button resetFolder = new() { Content = "Use Default" };
    readonly TextBlock folder = Ui.Text("", "SecondaryBody");
    readonly TextBlock folderError = Ui.Text("", "SecondaryCaption");
    bool changingFolder;

    public SettingsDialog(XamlRoot root, WindowId windowId, AppSettings settings, IReadOnlyDictionary<ReadingModel, ModelSetup> setups, Conversion conversion, Updates updates)
    {
        this.setups = setups;
        this.conversion = conversion;
        this.settings = settings;
        XamlRoot = root;
        Title = "Settings";
        CloseButtonText = "Done";
        DefaultButton = ContentDialogButton.Close;

        var spelling = Toggle("Check spelling",
                              "Words that aren’t in a Persian word list are compared with known words one letter away. A fix is kept only if the page image supports it almost as well, so names and old spellings stay as printed.",
                              settings.CheckSpelling, on => { settings.CheckSpelling = on; settings.Save(); }, out _);
        var reader = Toggle("Faster reader",
                            "Bina only: reads lines with the smaller 8-bit model. It can be quicker on some PCs, but makes a few more mistakes.",
                            settings.FastReader, on => { settings.FastReader = on; settings.Save(); }, out fastReader);

        var automatic = Toggle("Check for updates automatically",
                               "Once a day, Barg asks GitHub if there’s a new version. You choose when to install it.",
                               updates.Automatic, on => updates.Automatic = on, out _);
        var check = new Button { Content = "Check for Updates…" };
        check.Click += (_, _) => updates.Check();

        // One choice per model; a model that isn't on this PC yet is downloaded from the setup page, after its licence.
        foreach (var model in Enum.GetValues<ReadingModel>())
        {
            var card = ModelStore.CardFor(model);
            picker.Items.Add(new RadioButton
            {
                Content = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        Ui.Text(SetupView.DisplayName(card)),
                        Ui.Text(model == ReadingModel.Bina
                            ? $"By {card.Author}, {card.LicenseName}: non-commercial use only."
                            : $"By {card.Author}, {card.LicenseName}: any use. Its own line detector and reader; no Bina files needed.", "SecondaryCaption"),
                    },
                },
                Tag = model,
            });
        }
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(picker, "Reading model");
        picker.SelectedIndex = (int)settings.Reader;
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedItem is RadioButton { Tag: ReadingModel model } && model != settings.Reader)
            {
                settings.Reader = model;
                settings.Save();
                Update();
            }
        };

        var models = new StackPanel { Spacing = 8 };
        foreach (var model in Enum.GetValues<ReadingModel>()) models.Children.Add(ModelCard(setups[model]));
        chooseFolder.Click += async (_, _) => await ChangeFolder(windowId, reset: false);
        resetFolder.Click += async (_, _) => await ChangeFolder(windowId, reset: true);
        Closing += (_, args) => args.Cancel = changingFolder;
        folderError.Visibility = Visibility.Collapsed;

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
                    Header("Reading Model"),
                    new Border { Style = Styles.Get("Card"), Child = picker },
                    reader,
                    Header("Model Folder"),
                    folder,
                    Ui.Text("Barg copies missing models to the new folder and keeps the originals. Choose a dedicated folder for both models.", "SecondaryCaption"),
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { chooseFolder, resetFolder } },
                    folderError,
                    models,
                    Header("Updates"),
                    automatic,
                    check,
                    Header("About"),
                    About(),
                },
            },
        };

        foreach (var setup in setups.Values) setup.Changed += Update;
        conversion.Changed += Update;
        Closed += (_, _) =>
        {
            foreach (var setup in setups.Values) setup.Changed -= Update;
            conversion.Changed -= Update;
        };
        Update();
    }

    /// A model's files: status, and Check, Show and Delete once installed. One that isn't on this PC
    /// has Download, which chooses it and goes to the setup page, where its licence is.
    Border ModelCard(ModelSetup setup)
    {
        var card = setup.Card;
        var status = new TextBlock { Style = Styles.Get("SecondaryBody"), TextWrapping = TextWrapping.Wrap };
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
                        Ui.Text($"Delete {SetupView.DisplayName(card)}?", "BodyStrongTextBlockStyle"),
                        Ui.Text($"Barg will ask before downloading it again ({Ui.Bytes(card.DownloadSize)}).", "SecondaryBody"),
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
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { check, show, delete } };
        var download = new Button { Content = $"Download ({Ui.Bytes(card.DownloadSize)})…" };
        download.Click += (_, _) =>
        {
            picker.SelectedIndex = (int)card.Model;  // its handler saves the choice
            Hide();  // the main window then shows the setup page with this model selected
        };
        cards[card.Model] = (status, actions, download);
        return new Border
        {
            Style = Styles.Get("Card"),
            Child = new StackPanel { Spacing = 8, Children = { Ui.Text(SetupView.DisplayName(card)), status, actions, download } },
        };
    }

    bool Busy => conversion.IsRunning || setups.Values.Any(s => s.Current is ModelSetup.Phase.Checking or ModelSetup.Phase.Downloading);

    async Task ChangeFolder(WindowId windowId, bool reset)
    {
        if (Busy || changingFolder) return;
        changingFolder = true;
        folderError.Visibility = Visibility.Collapsed;
        Update();
        try
        {
            string? path = null;
            if (!reset)
            {
                var selected = await new FolderPicker(windowId).PickSingleFolderAsync();
                if (selected is null || Busy) return;
                path = selected.Path;
            }
            var installed = setups.Values.Select(s => s.Models).OfType<InstalledModels>();
            string root = await ModelFolder.Current.Select(path, installed);
            conversion.ReleaseModels();
            await Task.WhenAll(setups.Values.Select(s => s.ChangeFolder(root)));
        }
        catch (Exception e)
        {
            folderError.Text = $"Couldn’t change the model folder. {e.Message}";
            folderError.Visibility = Visibility.Visible;
        }
        finally
        {
            changingFolder = false;
            Update();
        }
    }

    void Update()
    {
        folder.Text = changingFolder ? "Changing folder…" : setups[settings.Reader].Folder;
        chooseFolder.IsEnabled = !changingFolder && !Busy;
        resetFolder.IsEnabled = chooseFolder.IsEnabled && setups[settings.Reader].Folder != ModelFolder.Current.Default;
        foreach (var (model, (status, actions, download)) in cards)
        {
            var setup = setups[model];
            status.Text = setup.Current switch
            {
                ModelSetup.Phase.Checking => "Checking…",
                ModelSetup.Phase.Ready => "Installed and verified",
                ModelSetup.Phase.Downloading => "Downloading…",
                ModelSetup.Phase.NeedsDownload { Damaged: true } => "Damaged",
                ModelSetup.Phase.NeedsDownload => "Not in this folder",
                ModelSetup.Phase.Failed failure => failure.Message,
                _ => "Error",
            };
            bool enabled = setup.Models is not null && !conversion.IsRunning && !changingFolder;
            foreach (var button in actions.Children.OfType<Button>()) button.IsEnabled = enabled;
            bool missing = setup.Current is ModelSetup.Phase.NeedsDownload or ModelSetup.Phase.Failed;
            actions.Visibility = missing ? Visibility.Collapsed : Visibility.Visible;
            download.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
            download.IsEnabled = !conversion.IsRunning && !changingFolder;
        }
        picker.IsEnabled = !conversion.IsRunning && !changingFolder;
        fastReader.IsEnabled = settings.Reader == ReadingModel.Bina;
    }

    static TextBlock Header(string text) =>
        new() { Text = text, Style = Styles.Get("BodyStrongTextBlockStyle"), Margin = new Thickness(0, 16, 0, 4) };

    /// A setting card: title and description, with its switch on the trailing edge.
    static Border Toggle(string title, string description, bool isOn, Action<bool> changed, out ToggleSwitch toggle)
    {
        toggle = new ToggleSwitch { IsOn = isOn, OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, title);
        var control = toggle;
        control.Toggled += (_, _) => changed(control.IsOn);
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
                    control,
                },
            },
        };
    }

    /// Credits for the app, the OCR model, the word list and the libraries it ships.
    static StackPanel About()
    {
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
        Entry($"Barg {Updates.Version}", ("© 2026 Sallar Kaboli. Free and open source under the ", null), ("MIT License", "https://opensource.org/license/mit"), (".", null));
        Entry(ModelStore.Bina.Name,
              ("OCR model by ", null), ("Reza2kn", ModelStore.Bina.AuthorUrl.ToString()), (", licensed ", null),
              ("CC BY-NC 4.0", ModelStore.Bina.LicenseUrl.ToString()),
              (": non-commercial use only. Not included with Barg; downloaded from its author’s repository after you accept the license. The model’s metadata names ", null),
              ("OCRia-nano-1", "https://huggingface.co/llamaindex/OCRia-nano-1"), (" as its base, whose license may also apply.", null));
        Entry(ModelStore.Ketab.Name,
              ("OCR model and code by ", null), ("iw4p", "https://github.com/iw4p/ketab-ocr"), (", © 2026 iw4p, licensed ", null),
              ("Apache-2.0", ModelStore.Ketab.LicenseUrl.ToString()),
              (". The model is not included with Barg; it is downloaded from its ", null), ("author’s repository", ModelStore.Ketab.AuthorUrl.ToString()),
              (" when you choose it. Its line detector is ", null), ("PaddleOCR", "https://github.com/PaddlePaddle/PaddleOCR"),
              (" PP-OCRv5 mobile (Apache-2.0), exported to ONNX by iw4p. Barg’s right-to-left ordering, used with both models, is a C# port of Ketab OCR’s bidi.py, and its Ketab line preparation adapts Ketab OCR’s own, both under Apache-2.0; the license text is in Barg’s Licenses folder.", null));
        Entry("wordfreq Persian word list",
              ("Word frequencies from ", null), ("wordfreq", "https://github.com/rspeer/wordfreq"), (" by Robyn Speer, licensed ", null),
              ("CC BY-SA 4.0", "https://creativecommons.org/licenses/by-sa/4.0/"),
              (", built from Wikipedia, OPUS subtitles and other sources. Barg ships its Persian list for the spelling check: the 30,000 words written only in Persian letters, with their frequencies, reformatted as a plain text file.", null));
        Entry("Libraries",
              ("ONNX Runtime", "https://github.com/microsoft/onnxruntime"), (" (MIT), ", null),
              ("PDFium", "https://pdfium.googlesource.com/pdfium/"), (" from ", null), ("pdfium-binaries", "https://github.com/bblanchon/pdfium-binaries"),
              (" (BSD 3-Clause and Apache 2.0), ", null), ("WinSparkle", "https://winsparkle.org"),
              (" (MIT), and the ", null), ("Windows App SDK", "https://github.com/microsoft/WindowsAppSDK"), (" (MIT).", null));
        return credits;
    }
}

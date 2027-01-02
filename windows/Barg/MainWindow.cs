using System.ComponentModel;
using System.Diagnostics;
using BargCore;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.System;

namespace Barg;

/// Barg's one window: model setup, then the drop well, progress, the finished book or an error.
sealed class MainWindow : Window
{
    enum Screen { Checking, Setup, Idle, Running, Finished, Failed }

    readonly IReadOnlyDictionary<ReadingModel, ModelSetup> setups;
    readonly Conversion conversion;
    readonly AppSettings settings;
    readonly nint handle;
    readonly ContentControl content = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch,
        ContentTransitions = [new ContentThemeTransition()],
    };
    readonly Border dropOverlay;
    Screen? shown;
    SetupView? setupView;
    RunningView? runningView;
    DropWell? idleWell;
    string? waitingPdf;  // opened before the model was checked
    bool wasRunning;
    bool saving;

    /// The reading model chosen in Settings.
    ModelSetup setup => setups[settings.Reader];

    public MainWindow(IReadOnlyDictionary<ReadingModel, ModelSetup> setups, Conversion conversion, AppSettings settings, Updates updates, string? pdf)
    {
        this.setups = setups;
        this.conversion = conversion;
        this.settings = settings;
        waitingPdf = pdf;
        handle = WinRT.Interop.WindowNative.GetWindowHandle(this);

        Title = "Barg";
        SystemBackdrop = new MicaBackdrop();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Barg.ico"));
        var settingsButton = new Button
        {
            Content = new FontIcon { Glyph = "", FontSize = 16 },
            Style = Styles.Get("TitleBarButton"),
        };
        ToolTipService.SetToolTip(settingsButton, "Settings");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(settingsButton, "Settings");
        settingsButton.Click += async (_, _) =>
        {
            await new SettingsDialog(Content.XamlRoot, settings, setups, conversion, updates).ShowAsync();
            Update();  // the reading model may have changed
        };
        var titleBar = new TitleBar
        {
            Title = "Barg",
            IconSource = new ImageIconSource { ImageSource = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "Barg.png"))) },
            RightHeader = settingsButton,
        };
        titleBar.Resources["TitleBarMinDragRegionWidth"] = 4.0;  // the title and the empty middle are still drag area
        titleBar.LayoutUpdated += (_, _) => FitCaptionButtons(titleBar);  // the control resets it as the window changes
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(titleBar);
        // Otherwise the caption buttons keep the theme the app started in: dark on dark after a switch.
        AppWindow.TitleBar.PreferredTheme = TitleBarTheme.UseDefaultAppMode;
        // Tall caption buttons match the TitleBar control's 48 px; standard ones (32) sat above the gear.
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;

        dropOverlay = new Border { Style = Styles.Get("DropOverlay"), Child = new DropWell(DropPrompt(), targeted: true), Visibility = Visibility.Collapsed };
        var body = new Grid { Children = { content, dropOverlay } };
        Grid.SetRow(body, 1);
        var root = new Grid
        {
            RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition() },
            Children = { titleBar, body },
            AllowDrop = true,
        };
        root.DragOver += OnDragOver;
        root.DragLeave += (_, _) => ShowTargeted(false);
        root.Drop += OnDrop;
        var open = new KeyboardAccelerator { Modifiers = VirtualKeyModifiers.Control, Key = VirtualKey.O };
        open.Invoked += (_, e) => { e.Handled = true; ChoosePdf(); };
        root.KeyboardAccelerators.Add(open);
        root.Loaded += async (_, _) =>
        {
            await setup.Check();  // the chosen model first: the window waits for it
            foreach (var other in setups.Values.Where(s => s != setup)) await other.Check();
        };
        Content = root;

        Size(720, 640, minimumWidth: 600, minimumHeight: 480);  // tall enough for the whole setup page
        foreach (var s in setups.Values) s.Changed += Update;
        conversion.Changed += Update;
        Closed += (_, _) => conversion.Dispose();
        Update();
    }

    void Update()
    {
        if (setup.Models is not null && waitingPdf is { } pdf)
        {
            waitingPdf = null;
            Convert(pdf);  // raises Changed, which comes back here
            return;
        }

        switch (setup.Current)
        {
            case ModelSetup.Phase.Checking:
                Show(Screen.Checking, () => new StackPanel
                {
                    Spacing = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { new ProgressRing { IsActive = true }, new TextBlock { Text = "Checking the reading model…", Style = Styles.Get("SecondaryBody") } },
                });
                break;
            case ModelSetup.Phase.Ready:
                ShowConversion();
                break;
            default:
                Show(Screen.Setup, () => setupView = new SetupView(setups, settings, Update));
                setupView!.Update();
                break;
        }

        // Keep the PC awake while converting, and ask for attention when a long conversion ends.
        if (conversion.IsRunning != wasRunning)
        {
            Native.SetThreadExecutionState(conversion.IsRunning ? Native.KeepRunning | Native.KeepSystemAwake : Native.KeepRunning);
            if (wasRunning && conversion.Current is Conversion.Phase.Finished && Native.GetForegroundWindow() != handle)
            {
                var flash = new Native.FlashInfo
                {
                    Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.FlashInfo>(),
                    Window = handle,
                    Flags = Native.FlashTray | Native.FlashUntilForeground,
                };
                Native.FlashWindowEx(ref flash);
            }
            wasRunning = conversion.IsRunning;
        }
    }

    void ShowConversion()
    {
        switch (conversion.Current)
        {
            case Conversion.Phase.Idle:
                Show(Screen.Idle, () => idleWell = new DropWell(EmptyPrompt(), targeted: false));
                break;
            case Conversion.Phase.Running { Run: var run }:
                Show(Screen.Running, () => runningView = new RunningView(run, conversion.Cancel));
                runningView!.Update(run);
                break;
            case Conversion.Phase.Finished finished:
                Show(Screen.Finished, () => new ResultView(finished, OpenBook, ShowInExplorer, SaveAs, ChoosePdf));
                break;
            case Conversion.Phase.Failed failed:
                Show(Screen.Failed, () => new DropWell(FailedPrompt(failed), targeted: false));
                break;
        }
    }

    void Show(Screen screen, Func<UIElement> make)
    {
        if (shown == screen) return;  // the setup page follows a change of model itself
        shown = screen;
        content.Content = make();
    }

    async void ChoosePdf()
    {
        if (setup.Models is null || conversion.IsRunning) return;
        var picker = new FileOpenPicker(AppWindow.Id) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add(".pdf");
        if (await picker.PickSingleFileAsync() is { } file) Convert(file.Path);
    }

    void Convert(string pdf)
    {
        if (setup.Models is not { } models)
        {
            waitingPdf = pdf;
            return;
        }
        conversion.Convert(pdf, models, settings.CheckSpelling, settings.FastReader && models.Model == ReadingModel.Bina);
    }

    // MARK: Drag and drop

    bool CanDrop => setup.Models is not null && !conversion.IsRunning;

    async void OnDragOver(object sender, DragEventArgs e)
    {
        if (!CanDrop || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }
        var deferral = e.GetDeferral();
        bool pdf = (await e.DataView.GetStorageItemsAsync()).Any(IsPdf);
        e.AcceptedOperation = pdf ? DataPackageOperation.Copy : DataPackageOperation.None;
        if (pdf) e.DragUIOverride.Caption = "Convert";
        deferral.Complete();
        ShowTargeted(pdf);
    }

    async void OnDrop(object sender, DragEventArgs e)
    {
        ShowTargeted(false);
        if (!CanDrop || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        if ((await e.DataView.GetStorageItemsAsync()).FirstOrDefault(IsPdf) is StorageFile file) Convert(file.Path);
    }

    static bool IsPdf(IStorageItem item) => item is StorageFile && item.Path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    /// The empty window's well lights up; over a finished book or an error, the same well covers it.
    void ShowTargeted(bool targeted)
    {
        if (shown == Screen.Idle && idleWell is not null)
        {
            idleWell.Targeted = targeted;
            idleWell.Prompt = targeted ? DropPrompt() : EmptyPrompt();
        }
        else dropOverlay.Visibility = targeted && shown is Screen.Finished or Screen.Failed ? Visibility.Visible : Visibility.Collapsed;
    }

    // MARK: Prompts

    UIElement EmptyPrompt()
    {
        var choose = new Button { Content = "Choose PDF…", Style = Styles.Get("AccentButtonStyle") };
        choose.Click += (_, _) => ChoosePdf();
        return Ui.Prompt(new FontIcon { Glyph = "", FontSize = 40, Style = Styles.Get("SecondaryIcon") },
                         "Drop a Persian PDF",
                         "Barg reads a scanned or digital book and saves a right-to-left EPUB next to it.",
                         choose);
    }

    static UIElement DropPrompt() =>
        Ui.Prompt(new FontIcon { Glyph = "", FontSize = 40, Style = Styles.Get("AccentIcon") },
                  "Release to Convert", "The EPUB is saved next to the PDF.");

    UIElement FailedPrompt(Conversion.Phase.Failed failed)
    {
        var again = new Button { Content = "Try Again", Style = Styles.Get("AccentButtonStyle") };
        again.Click += (_, _) => Convert(failed.Pdf);
        var another = new Button { Content = "Choose Another PDF…" };
        another.Click += (_, _) => ChoosePdf();
        Ui.FocusWhenLoaded(again);
        var message = new TextBlock
        {
            Text = failed.Message,
            Style = Styles.Get("SecondaryBody"),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            MaxWidth = 480,
        };
        return Ui.Prompt(new FontIcon { Glyph = "", FontSize = 40, Style = Styles.Get("CriticalIcon") },
                         $"Couldn’t Convert “{Path.GetFileName(failed.Pdf)}”", message,
                         new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { again, another } });
    }

    // MARK: Files

    /// Opens the EPUB in the app Windows uses for .epub files (with none set, Windows asks which app);
    /// if the shell can't open it at all, shows it in File Explorer.
    void OpenBook(string epub)
    {
        try { Process.Start(new ProcessStartInfo(epub) { UseShellExecute = true }); }
        catch (Win32Exception) { ShowInExplorer(epub); }
    }

    /// Saves the finished book as text too. The dialog's own list chooses the format.
    async void SaveAs(Conversion.Phase.Finished finished)
    {
        if (saving) return;  // a fast double click would open two dialogs
        saving = true;
        string path = "";
        try
        {
            var picker = new FileSavePicker(AppWindow.Id)
            {
                SuggestedFolder = Path.GetDirectoryName(Path.GetFullPath(finished.Pdf)),
                SuggestedFileName = Path.GetFileNameWithoutExtension(finished.Pdf),
                DefaultFileExtension = ".txt",
            };
            picker.FileTypeChoices.Add("Plain Text", [".txt"]);
            picker.FileTypeChoices.Add("Markdown", [".md"]);
            if (await picker.PickSaveFileAsync() is not { } file) return;
            path = file.Path;
            TextExport.Write(finished.Result, TextExport.FormatFor(path), path);
        }
        catch (Exception e)
        {
            await new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = path.Length == 0 ? "Couldn’t Save the Book" : $"Couldn’t Save “{Path.GetFileName(path)}”",
                // .NET says only "Access to the path is denied", also for a file another app has open.
                Content = e is UnauthorizedAccessException
                    ? "The file may be open in another app, or you may not have permission to save here."
                    : e.Message,
                CloseButtonText = "OK",
                DefaultButton = ContentDialogButton.Close,
            }.ShowAsync();
        }
        finally { saving = false; }
    }

    static void ShowInExplorer(string path) => Process.Start("explorer.exe", $"/select,\"{path}\"");

    /// Puts the gear beside the minimize button. The stock title bar reserves
    /// AppWindow.TitleBar.RightInset for the caption buttons as if it were in effective pixels,
    /// but it is in physical ones: at 175% the gear sat about 90 pixels too far left.
    void FitCaptionButtons(TitleBar titleBar)
    {
        // A last layout pass comes after the window has closed, when AppWindow is null.
        if (AppWindow is null || titleBar.XamlRoot is null || VisualTreeHelper.GetChildrenCount(titleBar) == 0
            || VisualTreeHelper.GetChild(titleBar, 0) is not Grid { ColumnDefinitions.Count: 12 } layout) return;
        var rightPadding = layout.ColumnDefinitions[11];  // "RightPaddingColumn" in the control's template
        double width = AppWindow.TitleBar.RightInset / titleBar.XamlRoot.RasterizationScale;
        if (Math.Abs(rightPadding.Width.Value - width) > 0.5) rightPadding.Width = new GridLength(width);
    }

    /// Window size in effective pixels, scaled to the display.
    void Size(int width, int height, int minimumWidth, int minimumHeight)
    {
        double scale = Native.GetDpiForWindow(handle) / 96.0;
        AppWindow.Resize(new SizeInt32((int)(width * scale), (int)(height * scale)));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)(minimumWidth * scale);
            presenter.PreferredMinimumHeight = (int)(minimumHeight * scale);
        }
    }
}

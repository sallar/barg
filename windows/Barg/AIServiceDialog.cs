using System.Globalization;
using BargCore;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Run = Microsoft.UI.Xaml.Documents.Run;

namespace Barg;

/// Chooses the AI service for "Fix with AI": what each costs and does, side by side, then the user's
/// own key. Opened from Settings and before the first run. The same structure and copy as on the Mac.
sealed partial class AIServiceDialog : ContentDialog
{
    readonly AISetup setup;
    readonly FixableBook? book;  // the open book, for estimates from its real text
    readonly List<(AIModel? Model, Border Row, RadioButton Radio)> rows = [];
    readonly TextBlock keyTitle = Ui.Text("", "BodyStrongTextBlockStyle");
    readonly StackPanel guide = new() { Spacing = 6 };
    readonly StackPanel custom;
    readonly TextBox address = new() { Header = "Address", PlaceholderText = "https://example.com/v1" };
    readonly TextBox model = new() { Header = "Model", PlaceholderText = "The model’s name on that service" };
    readonly PasswordBox key = new();
    readonly StackPanel savedKey;
    readonly Button test = new() { VerticalAlignment = VerticalAlignment.Bottom };
    readonly Button remove = new() { Content = "Remove…", VerticalAlignment = VerticalAlignment.Bottom };
    readonly TextBlock removeTitle = Ui.Text("", "BodyStrongTextBlockStyle");
    readonly ProgressRing working = new() { Width = 16, Height = 16, IsActive = true };
    readonly FontIcon resultIcon = new() { FontSize = 16, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
    readonly TextBlock resultText = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    readonly Grid result;
    readonly TextBlock policy = new() { Style = Styles.Get("SecondaryCaption"), TextWrapping = TextWrapping.Wrap };
    AIModel? selected;
    CancellationTokenSource? checking;
    bool passed;

    /// The user finished with a service that is ready to use.
    public bool IsChosen { get; private set; }

    public AIServiceDialog(XamlRoot root, AISetup setup, FixableBook? book, string doneTitle)
    {
        this.setup = setup;
        this.book = book;
        XamlRoot = root;
        Title = "Choose an AI Service";
        PrimaryButtonText = doneTitle;
        CloseButtonText = "Cancel";
        DefaultButton = ContentDialogButton.Primary;
        Resources["ContentDialogMaxWidth"] = 760.0;  // the comparison needs more than the standard 548

        var draft = setup.Draft;
        selected = draft.Model;
        address.Text = draft.CustomAddress;
        model.Text = draft.CustomModel;
        custom = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                Ui.Text("Enter the address that ends before “/chat/completions”. Barg hasn’t tested other services, so it can’t say what they cost or how well they work.", "SecondaryBody"),
                address,
                model,
            },
        };
        savedKey = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { new FontIcon { Glyph = "\uE8D7", FontSize = 16 }, new TextBlock { Text = "Saved on this PC" } },
        };

        var confirm = new Button { Content = "Remove", Style = Styles.Get("AccentButtonStyle") };
        remove.Flyout = new Flyout
        {
            Content = new StackPanel
            {
                Spacing = 12,
                MaxWidth = 300,
                Children =
                {
                    removeTitle,
                    Ui.Text("It’s deleted from Windows Credential Manager. To stop it from working anywhere, delete it on the provider’s page too.", "SecondaryBody"),
                    confirm,
                },
            },
        };
        confirm.Click += (_, _) =>
        {
            remove.Flyout.Hide();
            try { setup.RemoveKey(setup.ProviderOf(Draft)); ClearResult(); }
            catch (InvalidOperationException e) { ShowResult("\uE7BA", "CautionIcon", e.Message); }
            Update();
        };
        ToolTipService.SetToolTip(test, "Sends one made-up sentence. It costs less than a cent.");
        test.Click += async (_, _) => await Test();

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { test, remove } };
        Grid.SetColumn(actions, 1);
        var keyRow = new Grid
        {
            ColumnSpacing = 8,
            ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
            Children = { key, savedKey, actions },
        };
        Grid.SetColumn(resultText, 1);
        result = new Grid
        {
            ColumnSpacing = 8,
            ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition() },
            Children = { working, resultIcon, resultText },
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetLiveSetting(resultText, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);

        key.PasswordChanged += (_, _) => { if (key.Password.Length > 0) Edited(); else Update(); };
        address.TextChanged += (_, _) => Edited();
        model.TextChanged += (_, _) => Edited();

        string basis = book is null ? "For a typical 300-page book." : $"For this book, {book.PageCount:N0} {(book.PageCount == 1 ? "page" : "pages")}.";
        string day = setup.Models.PricesChecked.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture);
        var content = new StackPanel
        {
            Spacing = 12,
            Padding = new Thickness(0, 0, 16, 0),  // clear of the scroll bar
            Children =
            {
                Ui.Text("Fix with AI sends a book’s text to a service you choose, using your own account there. You pay that service directly for what you use.", "SecondaryBody"),
                Comparison(),
                Ui.Text($"{basis} These are estimates from simulated book pages with known mistakes, checked on 12 real pages. Your cost could be half as much, or two and a half times as much. Prices were checked on {day} and can change.", "SecondaryCaption"),
                keyTitle,
                guide,
                custom,
                keyRow,
                result,
                policy,
            },
        };
        keyTitle.Margin = new Thickness(0, 8, 0, 0);
        AutomationProperties.SetHeadingLevel(keyTitle, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        void Fit() => content.Width = Math.Clamp(root.Size.Width - 80, 480, 696);
        void RootChanged(XamlRoot sender, XamlRootChangedEventArgs e) => Fit();
        Fit();
        root.Changed += RootChanged;

        PrimaryButtonClick += (_, e) => { e.Cancel = true; Finish(); };
        Closed += (_, _) => { root.Changed -= RootChanged; checking?.Cancel(); };
        ShowSelected();
    }

    AIDraft Draft => new(selected, key.Password, address.Text, model.Text);

    // MARK: Comparison

    static readonly (string Title, Func<AIEstimate, string> Value)[] Columns =
    [
        ("Cost", e => e.CostText),
        ("Time", e => e.TimeText),
        ("Misread Words Fixed", e => e.MisreadWordsFixedText),
        ("Changes That Are Right", e => e.ChangesRightText),
    ];
    const double ColumnWidth = 82;  // leaves the longest tested name one line in the smallest window

    static Grid RowGrid()
    {
        var grid = new Grid { ColumnDefinitions = { new ColumnDefinition() } };
        foreach (var _ in Columns) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ColumnWidth) });
        return grid;
    }

    Border Comparison()
    {
        var table = new StackPanel();
        var header = RowGrid();
        header.Padding = new Thickness(12, 8, 12, 8);
        for (int i = 0; i < Columns.Length; i++)
        {
            var title = Ui.Text(Columns[i].Title, "SecondaryCaption");
            (title.TextAlignment, title.VerticalAlignment) = (TextAlignment.Right, VerticalAlignment.Bottom);
            title.Margin = new Thickness(4, 0, 0, 0);
            AutomationProperties.SetAccessibilityView(title, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);  // each row says its own
            Grid.SetColumn(title, i + 1);
            header.Children.Add(title);
        }
        table.Children.Add(header);
        foreach (var provider in setup.Models.Providers)
            foreach (var m in provider.Models) AddRow(table, m, m.Name, provider.Name);
        AddRow(table, null, AIProvider.Custom.Name, "Any that works like OpenAI’s, or a server of your own");
        return new Border { Style = Styles.Get("Card"), Padding = new Thickness(0), Child = table };
    }

    void AddRow(StackPanel table, AIModel? rowModel, string name, string detail)
    {
        var estimate = rowModel is null ? null
            : book is null ? setup.Models.TypicalEstimate(rowModel) : setup.Models.Estimate(rowModel, book.Pages, book.Reader);
        UIElement second = Ui.Text(detail, "SecondaryCaption");
        if (rowModel is { Suggested: true })
            second = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { second, new Border { Style = Styles.Get("AccentTag"), VerticalAlignment = VerticalAlignment.Center, Child = new TextBlock { Text = "Suggested", Style = Styles.Get("AccentCaption") } } } };
        var radio = new RadioButton
        {
            GroupName = "AIService",
            IsChecked = rowModel == selected,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new StackPanel { Children = { Ui.Text(name, "BodyStrongTextBlockStyle"), second } },
        };
        var grid = RowGrid();
        grid.Children.Add(radio);
        string spoken = $"{name}, {detail}";
        if (estimate is not null)
        {
            for (int i = 0; i < Columns.Length; i++)
            {
                string text = Columns[i].Value(estimate);
                var value = new TextBlock { Text = text, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(value, i + 1);
                grid.Children.Add(value);
                spoken += $". {Columns[i].Title}: {text}";
            }
        }
        else
        {
            var untested = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            string text = rowModel is null ? "Not tested" : "Not tested yet";
            untested.Children.Add(new TextBlock { Text = text, Style = Styles.Get("SecondaryBody"), HorizontalAlignment = HorizontalAlignment.Right });
            spoken += $". {text}";
            if (rowModel?.PriceText is { } price)
            {
                untested.Children.Add(new TextBlock { Text = price, Style = Styles.Get("SecondaryCaption"), HorizontalAlignment = HorizontalAlignment.Right });
                spoken += $". {price}";
            }
            Grid.SetColumn(untested, 1);
            Grid.SetColumnSpan(untested, Columns.Length);
            grid.Children.Add(untested);
        }
        AutomationProperties.SetName(radio, spoken);
        var row = new Border { Child = grid };
        row.Tapped += (_, _) => { if (radio.IsEnabled) radio.IsChecked = true; };  // the whole row
        radio.Checked += (_, _) =>
        {
            var before = setup.ProviderOf(Draft);
            selected = rowModel;
            if (setup.ProviderOf(Draft) != before) key.Password = "";
            ClearResult();
            ShowSelected();
        };
        rows.Add((rowModel, row, radio));
        table.Children.Add(new Border { Style = Styles.Get("Divider") });
        table.Children.Add(row);
    }

    // MARK: Key

    /// The guide, fields and policy of the selected service's provider.
    void ShowSelected()
    {
        foreach (var (rowModel, row, _) in rows) row.Style = Styles.Get(rowModel == selected ? "TableRowSelected" : "TableRow");
        var provider = setup.ProviderOf(Draft);
        bool isCustom = selected is null;
        keyTitle.Text = isCustom ? "Your Service" : $"Your {provider.Name} Key";
        custom.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
        key.Header = isCustom ? "Key" : null;
        key.PlaceholderText = isCustom ? "If the service needs one" : "Paste your key";
        AutomationProperties.SetName(key, isCustom ? "Key" : $"{provider.Name} key");
        test.Content = isCustom ? "Test" : "Test Key";
        removeTitle.Text = isCustom ? "Remove this service’s key?" : $"Remove your {provider.Name} key?";

        guide.Children.Clear();
        if (provider is { KeyPage: { } keyPage, BillingPage: { } billingPage })
        {
            Step(1, new Run { Text = "Sign in or make an account, then create a key on " }, Link($"{provider.Name}’s key page", keyPage), new Run { Text = "." });
            Step(2, new Run { Text = "Add a few dollars of credit on " }, Link("its billing page", billingPage), new Run { Text = $". {provider.KeyNote}" });
            Step(3, new Run { Text = $"Paste the key here. It’s kept in Windows Credential Manager and only sent to {provider.Name}." });
        }

        policy.Inlines.Clear();
        policy.Inlines.Add(new Run { Text = provider.DataPolicy });
        for (int i = 0; i < provider.PolicyPages.Count; i++)
        {
            policy.Inlines.Add(new Run { Text = "  " });
            policy.Inlines.Add(Link(i == 0 ? $"How {provider.Name} handles your text" : "More details", provider.PolicyPages[i]));
        }
        Update();
    }

    void Step(int number, params Inline[] inlines)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
        foreach (var inline in inlines) text.Inlines.Add(inline);
        Grid.SetColumn(text, 1);
        guide.Children.Add(new Grid
        {
            ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(24) }, new ColumnDefinition() },
            Children = { new TextBlock { Text = $"{number}.", Style = Styles.Get("SecondaryBody") }, text },
        });
    }

    internal static Hyperlink Link(string text, Uri page) => new() { NavigateUri = page, Inlines = { new Run { Text = text } } };

    void Update()
    {
        bool isSaved = setup.HasKey(Draft), showsSaved = isSaved && key.Password.Length == 0, isBusy = checking is not null;
        guide.Visibility = selected is not null && !isSaved ? Visibility.Visible : Visibility.Collapsed;
        savedKey.Visibility = remove.Visibility = showsSaved ? Visibility.Visible : Visibility.Collapsed;
        key.Visibility = showsSaved ? Visibility.Collapsed : Visibility.Visible;
        key.IsEnabled = remove.IsEnabled = address.IsEnabled = model.IsEnabled = !isBusy;
        test.IsEnabled = IsPrimaryButtonEnabled = !isBusy && setup.IsComplete(Draft);
        foreach (var (_, _, radio) in rows) radio.IsEnabled = !isBusy;
    }

    /// A test is about the key and model it was made with.
    void Edited()
    {
        ClearResult();
        Update();
    }

    void ClearResult()
    {
        passed = false;
        result.Visibility = Visibility.Collapsed;
    }

    void ShowResult(string? glyph, string style, string text)
    {
        working.Visibility = glyph is null ? Visibility.Visible : Visibility.Collapsed;
        resultIcon.Visibility = glyph is null ? Visibility.Collapsed : Visibility.Visible;
        if (glyph is not null) (resultIcon.Glyph, resultIcon.Style) = (glyph, Styles.Get(style));
        resultText.Text = text;
        result.Visibility = Visibility.Visible;
        UpdateLayout();  // the text's full height, or only its first line is scrolled to
        result.StartBringIntoView();
    }

    async Task Test()
    {
        if (checking is not null) return;
        var draft = Draft;
        string provider = draft.IsCustom ? "the service" : setup.ProviderOf(draft).Name;
        checking = new CancellationTokenSource();
        var token = checking.Token;
        ShowResult(null, "", $"Asking {provider} about one made-up sentence…");
        Update();
        try
        {
            var error = await setup.Test(draft, token);
            if (token.IsCancellationRequested) return;
            if (error is null)
            {
                key.Password = "";  // saved now
                ShowResult("\uEC61", "SuccessIcon", draft.IsCustom ? "The service answered as it should." : "Your key works.");
                passed = true;
            }
            else ShowResult("\uE7BA", "CautionIcon", error.Message);
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException e) { ShowResult("\uE7BA", "CautionIcon", e.Message); }  // the key couldn't be saved
        finally
        {
            checking = null;
            Update();
        }
    }

    /// A key that hasn't been tried is tested first, so a typing mistake shows here and not mid-book.
    async void Finish()
    {
        if (!passed && (selected is null || key.Password.Length > 0 || !setup.HasKey(Draft)))
        {
            await Test();
            if (!passed) return;
        }
        setup.Choose(Draft);
        IsChosen = true;
        Hide();
    }
}

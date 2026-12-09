using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Ink;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace EchoWaveFrontend;

public partial class MainWindow : Window
{
    private readonly Brush _blue = new SolidColorBrush(Color.FromRgb(29, 78, 216));
    private readonly Brush _text = new SolidColorBrush(Color.FromRgb(32, 33, 36));
    private readonly Brush _muted = new SolidColorBrush(Color.FromRgb(107, 114, 128));
    private readonly Brush _border = new SolidColorBrush(Color.FromRgb(215, 218, 224));
    private readonly Brush _panel = new SolidColorBrush(Color.FromRgb(247, 248, 250));
    private readonly Brush _green = new SolidColorBrush(Color.FromRgb(21, 128, 61));
    private readonly Brush _orange = new SolidColorBrush(Color.FromRgb(180, 83, 9));
    private readonly Brush _red = new SolidColorBrush(Color.FromRgb(185, 28, 28));
    private readonly Brush _yellow = new SolidColorBrush(Color.FromRgb(202, 138, 4));
    private readonly Brush _dark = new SolidColorBrush(Color.FromRgb(23, 24, 28));

    private UserRole _role = UserRole.Annotator;
    private UserView? _currentUser;
    private TaskView? _currentTask;
    private LoopView? _currentLoop;
    private string _currentScreen = "SignIn";
    private readonly ApiClient _api = new();

    // ---------- Prototype workflow state ----------
    private int _currentFrame = 7;
    private readonly HashSet<int> _anchorFrames = [0, 7, 15, 23];
    private readonly HashSet<int> _annotatedAnchorFrames = [0, 7];
    private readonly HashSet<int> _reviewedFlaggedFrames = [];
    private readonly Dictionary<int, string> _flagStatus = new()
    {
        [12] = "Reviewing now",
        [11] = "Corrected by you · verified",
        [19] = "Awaiting review",
        [5] = "Awaiting review"
    };
    private bool _propagationComplete;
    private bool _submitted;
    private bool _approved;
    private bool _repropagationRunning;
    private int _currentFlaggedFrame = 12;
    private InkCanvas? _workspaceInk;
    private InkCanvas? _reviewInk;
    private Slider? _workspaceSlider;
    private IReadOnlyList<FrameView> _currentFrames = [];
    private double _workspaceZoom = 1.0;
    private bool _isChangingFrame;
    private byte[]? _loadedMaskPng;
    private ReviewQueueView? _reviewQueue;
    private string _reviewFrameFilter = "Flagged";
    private byte[]? _reviewLoadedMaskPng;
    private JobView? _liveRepropagation;
    private TextBlock? _liveRepropagationStatus;
    private ProgressBar? _liveRepropagationProgress;
    private FrameProgress? _liveRepropagationFrames;

    public MainWindow()
    {
        InitializeComponent();
        ShowSignIn();
    }

    // ---------- Small UI helpers ----------

    private TextBlock Txt(string text, double size = 14, bool bold = false, Brush? color = null)
        => new()
        {
            Text = text,
            FontSize = size,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = color ?? _text,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0)
        };

    private Button Btn(string text, Action? action = null, bool primary = false, double height = 38)
    {
        var b = new Button
        {
            Content = text,
            Height = height,
            Padding = new Thickness(16, 8, 16, 8),
            Margin = new Thickness(0),
            FontSize = 13,
            FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
            Background = primary ? _blue : Brushes.White,
            Foreground = primary ? Brushes.White : _text,
            BorderBrush = primary ? _blue : _border,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        if (action != null) b.Click += (_, _) => action();
        return b;
    }

    private Border Card(UIElement child, double padding = 16)
        => new()
        {
            Child = child,
            Padding = new Thickness(padding),
            BorderBrush = _border,
            BorderThickness = new Thickness(1),
            Background = Brushes.White,
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(0, 0, 0, 12)
        };

    private StackPanel Stack(params UIElement[] children)
    {
        var s = new StackPanel();
        foreach (var child in children) s.Children.Add(child);
        return s;
    }

    private Grid GridWithColumns(params double[] widths)
    {
        var g = new Grid();
        foreach (var w in widths)
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w, GridUnitType.Star) });
        return g;
    }

    private Grid WithInspector(UIElement main, UIElement inspector, double width = 265)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
        AddTo(grid, main, 0);
        AddTo(grid, new Border
        {
            Child = inspector, Margin = new Thickness(14, 0, 0, 0), Padding = new Thickness(14),
            BorderBrush = _border, BorderThickness = new Thickness(1), Background = _panel
        }, 1);
        return grid;
    }

    private void SetContent(UIElement element)
    {
        RootGrid.Children.Clear();
        RootGrid.Children.Add(element);
        Title = $"EchoWave — {GetScreenTitle(_currentScreen)}";
    }

    private string GetScreenTitle(string screen) => screen switch
    {
        "SignIn" => "Sign in",
        "ManagerDatasets" => "Datasets & tasks",
        "ManagerAccounts" => "Annotator accounts",
        "ManagerSettings" => "Settings",
        "EvaluationReport" => "Model evaluation",
        "CreateTask" => "Create & assign task",
        "AnnotatorTasks" => "My tasks",
        "Workspace" => "Annotation workspace",
        "QualityCheck" => "Quality check & submit",
        "ReviewerReviews" => "My reviews",
        "ReviewFlagged" => "Review flagged frame",
        "Repropagation" => "Re-propagation in progress",
        "Approval" => "Completeness & approval",
        _ => "Prototype"
    };

    private void AddTo(Grid g, UIElement e, int col, int row = 0)
    {
        Grid.SetColumn(e, col);
        Grid.SetRow(e, row);
        g.Children.Add(e);
    }

    private Border Header(string user, string role)
    {
        var g = new Grid { Height = 51, Background = _panel };
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var brand = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(20, 0, 0, 0) };
        brand.Children.Add(Txt("EchoWave", 17, true));
        var page = Txt(GetScreenTitle(_currentScreen), 12, false, _muted);
        page.Margin = new Thickness(14, 2, 0, 0);
        brand.Children.Add(page);
        AddTo(g, brand, 0);

        var userText = Txt(user, 13, false, _text);
        userText.VerticalAlignment = VerticalAlignment.Center;
        userText.Margin = new Thickness(0, 0, 12, 0);
        AddTo(g, userText, 1);

        AddTo(g, new Border
        {
            Child = Txt(role, 12),
            BorderBrush = _border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 5, 12, 5),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 20, 0)
        }, 2);

        return new Border { Child = g, BorderBrush = _border, BorderThickness = new Thickness(0, 0, 0, 1) };
    }

    private bool IsNavActive(string label) => _currentScreen switch
    {
        "ManagerDatasets" or "CreateTask" => label == "Datasets & tasks",
        "ManagerAccounts" => label == "Annotator accounts",
        "ManagerSettings" => label == "Settings",
        "EvaluationReport" => label == "Model evaluation",
        "AnnotatorTasks" => label == "My tasks",
        "Workspace" => label.Contains("workspace", StringComparison.OrdinalIgnoreCase),
        "QualityCheck" => label.Contains("quality", StringComparison.OrdinalIgnoreCase),
        "ReviewerReviews" => label == "My reviews",
        "ReviewFlagged" => label.Contains("flagged", StringComparison.OrdinalIgnoreCase),
        "Repropagation" => label.Contains("re-propagation", StringComparison.OrdinalIgnoreCase),
        "Approval" => label.Contains("approval", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private DockPanel Shell(string user, string role, UIElement content, params (string label, Action action)[] nav)
    {
        var root = new DockPanel { Background = Brushes.White };
        var header = Header(user, role);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        // The manager has a persistent sidebar. Clinical roles share a compact top navigation.
        var isManager = role == "Manager";
        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(isManager ? 184 : 0) });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        var side = new StackPanel
        {
            Background = _panel,
            Orientation = isManager ? Orientation.Vertical : Orientation.Horizontal,
            Margin = isManager ? new Thickness(0, 10, 0, 0) : new Thickness(22, 0, 22, 0)
        };

        foreach (var (label, action) in nav)
        {
            var b = Btn(label, action);
            b.HorizontalContentAlignment = HorizontalAlignment.Left;
            b.BorderThickness = new Thickness(0);
            b.Background = IsNavActive(label) ? ColorBrush("#E8EEFF") : Brushes.Transparent;
            b.Foreground = IsNavActive(label) ? _blue : _text;
            b.FontWeight = IsNavActive(label) ? FontWeights.SemiBold : FontWeights.Normal;
            b.Padding = new Thickness(12, 6, 12, 6);
            b.Margin = new Thickness(5, 2, 5, 2);
            side.Children.Add(b);
        }

        if (isManager)
            AddTo(body, new Border { Child = side, Background = _panel, BorderBrush = _border, BorderThickness = new Thickness(0, 0, 1, 0) }, 0);
        else
        {
            DockPanel.SetDock(side, Dock.Top);
            root.Children.Add(side);
        }
        var scroll = new ScrollViewer
        {
            Content = content,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        AddTo(body, scroll, 1);
        root.Children.Add(body);
        return root;
    }

    private StackPanel Page(string title, string? subtitle = null)
    {
        var p = new StackPanel { Margin = new Thickness(24, 18, 24, 24) };
        p.Children.Add(Txt(title, 24, true));
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var t = Txt(subtitle, 13, false, _muted);
            t.Margin = new Thickness(0, 6, 0, 22);
            p.Children.Add(t);
        }
        else
        {
            p.Children.Add(new Border { Height = 18, Background = Brushes.Transparent });
        }
        return p;
    }

    private Brush StatusBrush(string text)
        => text.Contains("Approved") || text.Contains("Completed") ? _green :
           text.Contains("Returned") || text.Contains("Flagged") ? _orange :
           text.Contains("In progress") || text.Contains("InProgress") ? _yellow :
           text.Contains("Pending") || text.Contains("NotStarted") || text.Contains("Not started") ? _red :
           text.Contains("Under review") || text.Contains("UnderReview") ? _blue : _muted;

    // Status column whose text is yellow while in progress and red while pending / not started.
    private DataGridTextColumn StatusColumn(string path, double width)
    {
        var style = new Style(typeof(TextBlock));
        foreach (var (value, brush) in new[] { ("InProgress", _yellow), ("Pending", _red), ("NotStarted", _red) })
        {
            var trigger = new DataTrigger { Binding = new System.Windows.Data.Binding(path), Value = value };
            trigger.Setters.Add(new Setter(TextBlock.ForegroundProperty, brush));
            style.Triggers.Add(trigger);
        }
        return new DataGridTextColumn { Header = "STATUS", Binding = new System.Windows.Data.Binding(path), Width = width, ElementStyle = style };
    }

    private Border Status(string text)
    {
        var color = StatusBrush(text);

        return new Border
        {
            Child = Txt(text, 12, false, color),
            BorderBrush = color,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(8, 4, 8, 4),
            HorizontalAlignment = HorizontalAlignment.Left
        };
    }

    private DataGrid BasicGrid()
        => new()
        {
            AutoGenerateColumns = false,
            IsReadOnly = true,
            CanUserAddRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            BorderBrush = _border,
            BorderThickness = new Thickness(1),
            RowHeight = 38,
            Background = Brushes.White,
            AlternatingRowBackground = ColorBrush("#F8FAFC"),
            HorizontalGridLinesBrush = ColorBrush("#E7EBF0"),
            SelectionMode = DataGridSelectionMode.Single,
            SelectionUnit = DataGridSelectionUnit.FullRow,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
            FontSize = 13
        };

    private Button BackButton(Action action)
    {
        var b = Btn("‹", action, false, 38);
        b.Width = 42;
        b.FontSize = 24;
        b.Padding = new Thickness(0);
        return b;
    }

    // ---------- Sign in ----------

    private void SignOut()
    {
        _api.SignOut();
        _currentUser = null;
        _currentTask = null;
        _currentLoop = null;
        _reviewQueue = null;
        _reviewInk = null;
        _workspaceInk = null;
        _loadedMaskPng = null;
        _reviewLoadedMaskPng = null;
        ShowSignIn();
    }

    private void ShowSignIn()
    {
        _currentScreen = "SignIn";
        var root = new Grid { Background = ColorBrush("#F5F5F7") };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(.68, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var left = new StackPanel { Margin = new Thickness(48, 50, 60, 50) };
        left.Children.Add(Txt("EchoWave", 24, true));
        left.Children.Add(Txt("AI-based efficient annotation platform for ultrasound cine loops", 14, false, _muted));
        left.Children.Add(new Border { Height = 24, Background = Brushes.Transparent });
        left.Children.Add(Txt("YOUR ROLE DECIDES WHERE YOU LAND", 12, true, _muted));

        foreach (var role in new[]
        {
            ("Manager", "Datasets & tasks · manager dashboard"),
            ("Annotator", "My tasks · annotation workspace"),
            ("Expert reviewer", "My reviews · approval workflow")
        })
        {
            var r = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
            r.Children.Add(Txt(role.Item1, 15, true));
            r.Children.Add(Txt(role.Item2, 12, false, _muted));
            left.Children.Add(new Border
            {
                Child = r,
                BorderBrush = role.Item1 == "Manager" ? Brushes.Black : role.Item1 == "Annotator" ? Brushes.Gray : _orange,
                BorderThickness = new Thickness(4, 0, 0, 0),
                Padding = new Thickness(12, 0, 0, 0)
            });
        }

        left.Children.Add(new Border { Height = 24, Background = Brushes.Transparent });
        left.Children.Add(Txt("One account carries one role. The manager assigns roles; users cannot change their own role.", 12, false, _muted));
        left.Children.Add(new Border { Height = 10, Background = Brushes.Transparent });

        var username = new TextBox { Text = string.Empty, Height = 42, FontSize = 14 };
        var password = new PasswordBox { Height = 42, FontSize = 14 };

        var form = new StackPanel { MaxWidth = 420, VerticalAlignment = VerticalAlignment.Center };
        form.Children.Add(Txt("Sign in", 28, true));
        form.Children.Add(Txt("Use the account your manager set up for you.", 13, false, _muted));
        form.Children.Add(new Border { Height = 24, Background = Brushes.Transparent });
        form.Children.Add(Txt("Username", 12, false, _muted));
        form.Children.Add(username);
        form.Children.Add(new Border { Height = 14, Background = Brushes.Transparent });
        form.Children.Add(Txt("Password", 12, false, _muted));
        form.Children.Add(password);
        form.Children.Add(new Border { Height = 20, Background = Brushes.Transparent });

        form.Children.Add(Btn("Sign in", async () =>
        {
            if (string.IsNullOrWhiteSpace(username.Text))
            {
                MessageBox.Show("Enter your username.", "EchoWave", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                var login = await _api.SignInAsync(username.Text.Trim(), password.Password);
                _currentUser = login.User;
                _role = login.User.Role;
                NavigateHome();
            }
            catch (ApiException error)
            {
                var label = error.Code ?? ((int)error.StatusCode).ToString();
                MessageBox.Show(error.Message, $"EchoWave API ({label})", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (HttpRequestException)
            {
                MessageBox.Show(
                    "Cannot connect to the EchoWave API at http://localhost:5278. Start the backend and try again.",
                    "EchoWave API unavailable",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }, true, 46));

        form.Children.Add(new Border { Height = 18, Background = Brushes.Transparent });
        form.Children.Add(Txt("Forgot your password? Ask your manager to reset it — self-service reset is future scope, not in this prototype.", 12, false, _muted));

        AddTo(root, left, 0);
        AddTo(root, new Border
        {
            Child = form,
            Background = Brushes.White,
            BorderBrush = _border,
            BorderThickness = new Thickness(1, 0, 0, 0),
            Padding = new Thickness(60)
        }, 1);
        SetContent(root);
    }

    private void NavigateHome()
    {
        if (_role == UserRole.Manager) ShowManagerDatasets();
        else if (_role == UserRole.Annotator) ShowAnnotatorTasks();
        else ShowReviewerReviews();
    }

    // ---------- Manager screens ----------

    private async void ShowManagerDatasets()
    {
        IReadOnlyList<DatasetView> datasets;
        IReadOnlyList<TaskView> tasks;
        IReadOnlyList<UserView> people;
        try
        {
            datasets = await _api.GetDatasetsAsync();
            tasks = await _api.GetTasksAsync();
            people = await _api.GetUsersAsync();
        }
        catch (Exception error) when (error is ApiException or HttpRequestException)
        {
            ShowApiError(error);
            return;
        }

        _currentScreen = "ManagerDatasets";
        var loopCount = tasks.SelectMany(task => task.LoopIds).Distinct().Count();
        var p = Page("Datasets & tasks", $"{datasets.Count} datasets · {loopCount} assigned cine loops");

        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 18) };
        var newTask = Btn("New task", ShowCreateTask, true, 40);
        DockPanel.SetDock(newTask, Dock.Right);
        top.Children.Add(newTask);
        p.Children.Add(top);

        var ds = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 18) };
        var datasetSelection = new List<Button>();
        var taskHeading = Txt("TASKS IN ALL DATASETS", 12, true, _muted);
        var grid = BasicGrid();
        var peopleById = people.ToDictionary(person => person.Id);
        void ShowDatasetTasks(DatasetView? dataset)
        {
            taskHeading.Text = dataset is null ? "TASKS IN ALL DATASETS" : $"TASKS IN {dataset.Name.ToUpperInvariant()}";
            grid.ItemsSource = tasks.Where(task => dataset is null || task.DatasetId == dataset.Id).Select(task => new TaskRow(
                task.Name, task.Id.ToString(),
                peopleById.GetValueOrDefault(task.AnnotatorId)?.DisplayName ?? "Unknown",
                peopleById.GetValueOrDefault(task.ReviewerId)?.DisplayName ?? "Unknown",
                $"{task.EffectiveThreshold:0.00} · {(task.ThresholdOverride.HasValue ? "override" : "dataset default")}",
                task.Status, $"{task.LoopIds.Count} loops")).ToList();
            foreach (var item in datasetSelection)
                item.Background = Equals(item.Tag, dataset?.Id) ? ColorBrush("#EAF0FF") : Brushes.White;
        }
        foreach (var d in datasets)
        {
            var count = tasks.Where(task => task.DatasetId == d.Id).SelectMany(task => task.LoopIds).Distinct().Count();
            var tile = Btn("", () => ShowDatasetTasks(d), height: 82);
            tile.Content = Stack(Txt(d.Name, 15, true), Txt($"{count} assigned loops · LV cutoff {d.LVCavityThreshold:0.00}", 12, false, _muted));
            tile.HorizontalContentAlignment = HorizontalAlignment.Left;
            tile.Tag = d.Id;
            tile.Margin = new Thickness(0, 0, 8, 8);
            datasetSelection.Add(tile);
            ds.Children.Add(tile);
        }
        p.Children.Add(ds);
        var datasetBar = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var allDatasets = Btn("All datasets", () => ShowDatasetTasks(null), height: 30);
        DockPanel.SetDock(allDatasets, Dock.Right);
        datasetBar.Children.Add(allDatasets);
        taskHeading.VerticalAlignment = VerticalAlignment.Center;
        datasetBar.Children.Add(taskHeading);
        p.Children.Add(datasetBar);

        grid.Columns.Add(new DataGridTextColumn { Header = "TASK", Binding = new System.Windows.Data.Binding(nameof(TaskRow.Name)), Width = 2.2 * 120 });
        grid.Columns.Add(new DataGridTextColumn { Header = "ANNOTATOR", Binding = new System.Windows.Data.Binding(nameof(TaskRow.Annotator)), Width = 1.0 * 120 });
        grid.Columns.Add(new DataGridTextColumn { Header = "REVIEWER", Binding = new System.Windows.Data.Binding(nameof(TaskRow.Reviewer)), Width = 1.0 * 120 });
        grid.Columns.Add(new DataGridTextColumn { Header = "THRESHOLD", Binding = new System.Windows.Data.Binding(nameof(TaskRow.Threshold)), Width = 1.0 * 120 });
        grid.Columns.Add(new DataGridTextColumn { Header = "STATUS", Binding = new System.Windows.Data.Binding(nameof(TaskRow.Status)), Width = 1.2 * 140 });
        grid.Columns.Add(new DataGridTextColumn { Header = "LOOPS", Binding = new System.Windows.Data.Binding(nameof(TaskRow.Progress)), Width = 80 });
        ShowDatasetTasks(null);
        p.Children.Add(grid);

        p.Children.Add(Btn("Export approved loops from selected task", async () =>
        {
            if (grid.SelectedItem is not TaskRow row || !Guid.TryParse(row.Id, out var taskId)) return;
            try
            {
                var task = tasks.First(item => item.Id == taskId);
                var loops = await Task.WhenAll(task.LoopIds.Select(id => _api.GetLoopAsync(id)));
                var approved = loops.Where(loop => loop.Status == "Approved").Select(loop => loop.Id).ToArray();
                if (approved.Length == 0)
                {
                    MessageBox.Show("The selected task has no approved loops.", "EchoWave");
                    return;
                }
                var dialog = new Microsoft.Win32.SaveFileDialog { FileName = "echowave-approved.zip", Filter = "ZIP archive|*.zip" };
                if (dialog.ShowDialog(this) != true) return;
                var job = await _api.CreateExportAsync(approved);
                if (job.Status != "Succeeded") throw new InvalidOperationException(job.Error ?? "Export failed.");
                await File.WriteAllBytesAsync(dialog.FileName, await _api.DownloadExportAsync(job.Id));
                MessageBox.Show($"Exported {approved.Length} approved loops.", "EchoWave");
            }
            catch (Exception error) when (error is ApiException or HttpRequestException or IOException or InvalidOperationException)
            {
                ShowApiError(error);
            }
        }, false, 42));

        SetContent(Shell(_currentUser?.DisplayName ?? "Manager", "Manager", p,
            ("Datasets & tasks", ShowManagerDatasets),
            ("Annotator accounts", ShowManagerAccounts),
            ("Model evaluation", ShowEvaluationReport),
            ("Settings", ShowManagerSettings),
            ("Sign out", SignOut)));
    }

    private async void ShowManagerAccounts()
    {
        IReadOnlyList<UserView> people;
        try
        {
            people = await _api.GetUsersAsync();
        }
        catch (Exception error) when (error is ApiException or HttpRequestException)
        {
            ShowApiError(error);
            return;
        }

        _currentScreen = "ManagerAccounts";
        var active = people.Count(person => !person.IsSuspended);
        var p = Page("Annotator accounts", $"{people.Count} accounts · {active} active, {people.Count - active} suspended");
        var grid = BasicGrid();
        grid.Columns.Add(new DataGridTextColumn { Header = "PERSON", Binding = new System.Windows.Data.Binding("Name"), Width = 2 * 140 });
        grid.Columns.Add(new DataGridTextColumn { Header = "ROLE", Binding = new System.Windows.Data.Binding("Role"), Width = 1.2 * 140 });
        grid.Columns.Add(new DataGridTextColumn { Header = "OPEN WORK", Binding = new System.Windows.Data.Binding("Work"), Width = 1 * 140 });
        grid.Columns.Add(new DataGridTextColumn { Header = "STATUS", Binding = new System.Windows.Data.Binding("Status"), Width = 1.2 * 140 });
        grid.ItemsSource = people.Select(person => new
        {
            Name = $"{person.DisplayName} ({person.Username})",
            Role = person.Role == UserRole.ExpertReviewer ? "Expert reviewer" : person.Role.ToString(),
            Work = "See assigned tasks",
            Status = person.IsSuspended ? "Suspended" : "Active"
        }).ToList();
        var accountName = Txt("Select an account", 16, true);
        var accountDetails = Txt("Account details appear here.", 12, false, _muted);
        grid.CanUserSortColumns = false;
        var inspector = Stack(Txt("SELECTED ACCOUNT", 11, true, _muted), accountName, accountDetails);
        grid.SelectionChanged += (_, _) =>
        {
            var account = people.ElementAtOrDefault(grid.SelectedIndex);
            accountName.Text = account?.DisplayName ?? "Select an account";
            accountDetails.Text = account is null ? "Account details appear here." :
                $"{account.Username}\n{account.Role}\n{(account.IsSuspended ? "Suspended" : "Active")}";
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var label in new[] { "New account", "Suspend account" })
        {
            var placeholder = Btn(label);
            placeholder.IsEnabled = false;
            placeholder.Margin = new Thickness(0, 0, 0, 6);
            actions.Children.Add(placeholder);
        }
        inspector.Children.Add(Txt("Account changes are available through the manager API.", 12, color: _muted));
        inspector.Children.Add(actions);
        actions.Orientation = Orientation.Vertical;
        actions.HorizontalAlignment = HorizontalAlignment.Stretch;
        actions.Margin = new Thickness(0, 14, 0, 0);
        grid.MinHeight = 310;
        p.Children.Add(WithInspector(grid, inspector));
        SetContent(Shell(_currentUser?.DisplayName ?? "Manager", "Manager", p,
            ("Datasets & tasks", ShowManagerDatasets),
            ("Annotator accounts", ShowManagerAccounts),
            ("Model evaluation", ShowEvaluationReport),
            ("Settings", ShowManagerSettings),
            ("Sign out", SignOut)));
    }

    private async void ShowManagerSettings()
    {
        _currentScreen = "ManagerSettings";
        IReadOnlyList<DatasetView> datasets;
        InferenceStatus inference;
        try
        {
            datasets = await _api.GetDatasetsAsync();
            inference = await _api.GetInferenceStatusAsync();
        }
        catch (Exception error) when (error is ApiException or HttpRequestException)
        {
            ShowApiError(error);
            return;
        }
        if (_currentScreen != "ManagerSettings") return;
        var p = Page("Settings", "System settings, dataset defaults, and task overrides");
        var grid = GridWithColumns(1, 1);
        var system = Stack(Txt("SYSTEM", 12, true, _muted), Txt("Propagation model", 15, true),
            Txt($"{inference.ModelId} · {inference.ModelVersion} · {inference.Device}"),
            Status(inference.Ready ? "Service ready" : "Service unavailable"),
            Txt("Model and inference settings are configured on the server.", 12, color: _muted));
        var datasetPicker = new ComboBox { ItemsSource = datasets, DisplayMemberPath = nameof(DatasetView.Name), Height = 36 };
        var defaults = Txt("No dataset selected.", 13);
        datasetPicker.SelectionChanged += (_, _) =>
        {
            if (datasetPicker.SelectedItem is not DatasetView selected) return;
            defaults.Text = $"LV cavity cutoff · {selected.LVCavityThreshold:0.00}\nMyocardium cutoff · {selected.MyocardiumThreshold:0.00}\n"
                + $"Left atrium cutoff · {selected.LeftAtriumThreshold:0.00}\nMinimum anchors · {selected.MinimumAnchors}";
        };
        datasetPicker.SelectedIndex = 0;
        var dataset = Stack(Txt("DATASET", 12, true, _muted), datasetPicker, defaults,
            Txt("Defaults are read from the selected dataset.", 12, color: _muted));

        AddTo(grid, Card(system), 0);
        AddTo(grid, Card(dataset), 1);
        p.Children.Add(grid);
        p.Children.Add(Card(Stack(Txt("TASK", 12, true, _muted), Txt("Set a reliability override when creating an annotation task."))));
        SetContent(Shell(_currentUser?.DisplayName ?? "Manager", "Manager", p,
            ("Datasets & tasks", ShowManagerDatasets),
            ("Annotator accounts", ShowManagerAccounts),
            ("Model evaluation", ShowEvaluationReport),
            ("Settings", ShowManagerSettings),
            ("Sign out", SignOut)));
    }

    private void ShowEvaluationReport()
    {
        _currentScreen = "EvaluationReport";
        var path = FindProfessorEvaluationSummary();
        EvaluationSummary? report = null;
        string? error = null;
        if (path is null)
        {
            error = "No generated evaluation report was found. Run: python services/inference/scripts/professor_report.py";
        }
        else
        {
            try
            {
                report = JsonSerializer.Deserialize<EvaluationSummary>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (report is null) error = "The evaluation report is empty.";
            }
            catch (Exception exception) when (exception is IOException or JsonException)
            {
                error = $"The evaluation report could not be read: {exception.Message}";
            }
        }

        var page = Page("Dataset-level model evaluation", report is null
            ? "Verified evaluation output is unavailable"
            : $"Generated {report.GeneratedAt.ToLocalTime():dd MMM yyyy HH:mm} from the selected checkpoint and stored evaluation files");

        if (report is null)
        {
            page.Children.Add(Card(Stack(
                Txt("Evaluation report unavailable", 18, true, _red),
                Txt(error ?? "Unknown report error.", 13),
                Txt("The application intentionally does not substitute demonstration or invented numbers.", 12, false, _muted))));
        }
        else
        {
            var temporal = report.TemporalCalibration;
            var headline = new UniformGrid { Columns = 4 };
            headline.Children.Add(Card(Stack(Txt(report.Dataset.TestLoops.ToString(), 27), Txt("Held-out test loops", 12, false, _muted), Txt($"{report.Dataset.TestPatients} patients · {report.Dataset.TestFrames} frames · never used for tuning", 11, false, _muted))));
            headline.Children.Add(Card(Stack(Txt(report.Model.Version, 18, true), Txt(report.Model.Id, 12, false, _muted), Txt($"selected epoch {report.Model.SelectedEpoch} · anchor tracking", 11, false, _muted))));
            if (temporal?.TestOverall is { } overall)
            {
                headline.Children.Add(Card(Stack(Txt(overall.MeanDice.ToString("0.000"), 27), Txt("Anchor-tracking test Dice", 12, false, _muted), Txt("NIfTI · propagated masks · reference anchors", 11, false, _muted))));
                headline.Children.Add(Card(Stack(Txt($"{100.0 * overall.Flagged / overall.Frames:0.0}%", 27, false, _green), Txt($"Sent to review ({overall.Flagged} / {overall.Frames})", 12, false, _muted),
                    Txt($"{overall.BadCaught} of {overall.Bad} masks below Dice 0.80 caught", 11, false, _muted))));
            }
            else
            {
                headline.Children.Add(Card(Stack(Txt(report.PropagationOverall.OverallVideoDice.ToString("0.000"), 27), Txt("Overall cine Dice", 12, false, _muted), Txt("earlier baseline · MP4 · all three structures", 11, false, _muted))));
                headline.Children.Add(Card(Stack(Txt(report.Dataset.TotalPatients.ToString(), 27), Txt("CAMUS patients", 12, false, _muted), Txt("complete dataset", 11, false, _muted))));
            }
            page.Children.Add(headline);

            page.Children.Add(Txt("DATASET AND PATIENT-LEVEL SPLIT", 13, true, _muted));
            var splitGrid = BasicGrid();
            splitGrid.Columns.Add(new DataGridTextColumn { Header = "SPLIT", Binding = new System.Windows.Data.Binding(nameof(DatasetSplitMetric.Name)), Width = 110 });
            splitGrid.Columns.Add(new DataGridTextColumn { Header = "PATIENT RANGE", Binding = new System.Windows.Data.Binding(nameof(DatasetSplitMetric.Range)), Width = 190 });
            splitGrid.Columns.Add(new DataGridTextColumn { Header = "PATIENTS", Binding = new System.Windows.Data.Binding(nameof(DatasetSplitMetric.Patients)), Width = 90 });
            splitGrid.Columns.Add(new DataGridTextColumn { Header = "LOOPS", Binding = new System.Windows.Data.Binding(nameof(DatasetSplitMetric.Loops)), Width = 80 });
            splitGrid.Columns.Add(new DataGridTextColumn { Header = "CINE FRAMES", Binding = new System.Windows.Data.Binding(nameof(DatasetSplitMetric.SequenceFrames)), Width = 110 });
            splitGrid.Columns.Add(new DataGridTextColumn { Header = "ED/ES IMAGES", Binding = new System.Windows.Data.Binding(nameof(DatasetSplitMetric.EdEsImages)), Width = 110 });
            splitGrid.Columns.Add(new DataGridTextColumn { Header = "USE", Binding = new System.Windows.Data.Binding(nameof(DatasetSplitMetric.Use)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
            splitGrid.ItemsSource = report.Dataset.Splits;
            page.Children.Add(splitGrid);
            page.Children.Add(Txt("Validation rows use patients 401–450. Held-out test rows use patients 451–500.", 12, false, _muted));

            page.Children.Add(new Border { Height = 18, Background = Brushes.Transparent });
            page.Children.Add(Txt("CURRENT METHOD · ANCHOR TRACKING · R = AGREEMENT A, FLAGGED WHEN R < 0.80", 13, true, _muted));
            if (temporal is null)
            {
                page.Children.Add(Card(Stack(
                    Txt("Not yet available", 13, true, _muted),
                    Txt("The anchor-tracking calibration (calibrate_threshold.py --temporal) has no complete validation and test run yet. Regenerate the report with professor_report.py when it finishes.", 12))));
            }
            else
            {
                page.Children.Add(Txt(temporal.Method, 12, false, _muted));
                var temporalGrid = BasicGrid();
                temporalGrid.Columns.Add(new DataGridTextColumn { Header = "STRUCTURE", Binding = new System.Windows.Data.Binding(nameof(TemporalRow.Display)), Width = 160 });
                temporalGrid.Columns.Add(new DataGridTextColumn { Header = "SPLIT", Binding = new System.Windows.Data.Binding(nameof(TemporalRow.Split)), Width = 110 });
                temporalGrid.Columns.Add(new DataGridTextColumn { Header = "MEAN DICE", Binding = new System.Windows.Data.Binding(nameof(TemporalRow.MeanDice)), Width = 110 });
                temporalGrid.Columns.Add(new DataGridTextColumn { Header = "FLAGGED AT R < 0.80", Binding = new System.Windows.Data.Binding(nameof(TemporalRow.Flagged)), Width = 190 });
                temporalGrid.Columns.Add(new DataGridTextColumn { Header = "DICE < 0.80 CAUGHT", Binding = new System.Windows.Data.Binding(nameof(TemporalRow.BadCaught)), Width = 160 });
                temporalGrid.Columns.Add(new DataGridTextColumn { Header = "DICE < 0.85 CAUGHT", Binding = new System.Windows.Data.Binding(nameof(TemporalRow.Below085Caught)), Width = 160 });
                temporalGrid.ItemsSource = temporal.Rows.ToList();
                page.Children.Add(temporalGrid);
                if (temporal.TestOverall is { } testOverall)
                {
                    var accuracy = testOverall.MeanDice >= .85 ? "Met" : "Below target";
                    var catchResult = testOverall.Bad == 0 ? "No low-Dice masks" :
                        (testOverall.BadCaught / (double)testOverall.Bad >= .90 ? "Met" : "Below target");
                    var coverage = testOverall.PatientsWithBadMasks is { } patients
                        ? $" The low-Dice masks came from {patients} patients." : "";
                    page.Children.Add(Card(Stack(
                        Txt("PROJECT EVALUATION TARGETS", 12, true, _muted),
                        Txt($"Propagated Dice ≥ 0.85 · {accuracy}"),
                        Txt($"Flag ≥ 90% of masks below Dice 0.80 · {catchResult}.{coverage}"),
                        Txt("Approved-mask Dice and measured reviewer time require the independent review study.", 12, false, _muted))));
                }
                page.Children.Add(Txt("Too few frames fall below Dice 0.80 with anchor tracking to calibrate a threshold on them, so the LLD default 0.80 is kept; only the weight was chosen, on validation.", 12, false, _muted));
            }

            page.Children.Add(new Border { Height = 18, Background = Brushes.Transparent });
            page.Children.Add(Txt("SEGMENTATION METRICS · STRUCTURE-WISE AND LESION-WISE · TEST PATIENTS", 13, true, _muted));
            if (report.SegmentationMetrics is null)
            {
                page.Children.Add(Card(Txt("Not yet available: run services/inference/scripts/detailed_metrics.py, then professor_report.py.", 12)));
            }
            else
            {
                var metricsGrid = BasicGrid();
                metricsGrid.Columns.Add(new DataGridTextColumn { Header = "SET", Binding = new System.Windows.Data.Binding(nameof(SegmentationMetric.Set)), Width = 250 });
                metricsGrid.Columns.Add(new DataGridTextColumn { Header = "STRUCTURE", Binding = new System.Windows.Data.Binding(nameof(SegmentationMetric.Display)), Width = 110 });
                metricsGrid.Columns.Add(new DataGridTextColumn { Header = "IMAGES", Binding = new System.Windows.Data.Binding(nameof(SegmentationMetric.Images)), Width = 70 });
                metricsGrid.Columns.Add(new DataGridTextColumn { Header = "DICE", Binding = new System.Windows.Data.Binding(nameof(SegmentationMetric.Dice)), Width = 120 });
                metricsGrid.Columns.Add(new DataGridTextColumn { Header = "IOU", Binding = new System.Windows.Data.Binding(nameof(SegmentationMetric.Iou)), Width = 120 });
                metricsGrid.Columns.Add(new DataGridTextColumn { Header = "SENSITIVITY", Binding = new System.Windows.Data.Binding(nameof(SegmentationMetric.Sensitivity)), Width = 120 });
                metricsGrid.Columns.Add(new DataGridTextColumn { Header = "SPECIFICITY", Binding = new System.Windows.Data.Binding(nameof(SegmentationMetric.Specificity)), Width = 120 });
                metricsGrid.Columns.Add(new DataGridTextColumn { Header = "LESION DICE", Binding = new System.Windows.Data.Binding(nameof(SegmentationMetric.LesionDice)) { StringFormat = "0.000" }, Width = 100 });
                metricsGrid.Columns.Add(new DataGridTextColumn { Header = "LESION IOU", Binding = new System.Windows.Data.Binding(nameof(SegmentationMetric.LesionIou)) { StringFormat = "0.000" }, Width = 95 });
                metricsGrid.Columns.Add(new DataGridTextColumn { Header = "LESION SENS.", Binding = new System.Windows.Data.Binding(nameof(SegmentationMetric.LesionSensitivity)) { StringFormat = "0.000" }, Width = 100 });
                metricsGrid.Columns.Add(new DataGridTextColumn { Header = "DETECTED", Binding = new System.Windows.Data.Binding(nameof(SegmentationMetric.DetectionText)), Width = 90 });
                metricsGrid.Columns.Add(new DataGridTextColumn { Header = "EXTRA REGIONS", Binding = new System.Windows.Data.Binding(nameof(SegmentationMetric.FalsePositiveText)), Width = 150 });
                metricsGrid.ItemsSource = report.SegmentationMetrics;
                page.Children.Add(metricsGrid);
                page.Children.Add(Txt("Structure-wise: pixel metrics of each image, mean ± SD. Specificity counts every background pixel, so it is close to 1 by construction.", 12, false, _muted));
                page.Children.Add(Txt("Lesion-wise: each connected region is a lesion (BraTS 2023 matching). A missed region and every extra region touching no reference region count as 0; lesion-wise specificity is undefined, so pixel specificity is reported.", 12, false, _muted));
            }

            page.Children.Add(new Border { Height = 18, Background = Brushes.Transparent });
            page.Children.Add(Txt("READ FIRST · WHAT THE PROPAGATED-FRAME DICE MEASURES", 13, true, _muted));
            page.Children.Add(Card(Txt("CAMUS's expert drew masks only at ED and ES; the in-between reference masks are of undocumented origin. "
                + "A method that never looks at the images (ED mask blended into ES mask) matches them better than any method here "
                + "(first baseline row). Propagated-frame Dice, bad frames and flag recall therefore measure closeness to those masks, "
                + "not accuracy against an expert; the weight w = 0 and the weak-U finding are provisional.", 12)));
            page.Children.Add(Txt("AGAINST THE EXPERT MASKS ONLY · TEST PATIENTS · ONE ANCHOR, WHOLE HALF CYCLE", 13, true, _muted));
            if (report.ExpertEndpoints is null)
            {
                page.Children.Add(Card(Txt("Not yet available: run services/inference/scripts/expert_endpoint_eval.py, then professor_report.py.", 12)));
            }
            else
            {
                var expertGrid = BasicGrid();
                expertGrid.Columns.Add(new DataGridTextColumn { Header = "METHOD", Binding = new System.Windows.Data.Binding(nameof(BaselineMetric.Display)), Width = 270 });
                expertGrid.Columns.Add(new DataGridTextColumn { Header = "LV CAVITY", Binding = new System.Windows.Data.Binding(nameof(BaselineMetric.LVCavity)), Width = 260 });
                expertGrid.Columns.Add(new DataGridTextColumn { Header = "MYOCARDIUM", Binding = new System.Windows.Data.Binding(nameof(BaselineMetric.Myocardium)), Width = 260 });
                expertGrid.Columns.Add(new DataGridTextColumn { Header = "LEFT ATRIUM", Binding = new System.Windows.Data.Binding(nameof(BaselineMetric.LeftAtrium)), Width = 260 });
                expertGrid.ItemsSource = report.ExpertEndpoints.Methods;
                page.Children.Add(expertGrid);
                page.Children.Add(Txt("One expert mask (ED or ES) is the only anchor; the far frame is compared with the other expert mask, both directions. Harder than production, where no frame is more than half a stretch from a trusted one.", 12, false, _muted));
            }

            page.Children.Add(new Border { Height = 18, Background = Brushes.Transparent });
            page.Children.Add(Txt("BASELINES · TEST PATIENTS · REFERENCE ANCHORS", 13, true, _muted));
            if (report.Robustness is null)
            {
                page.Children.Add(Card(Txt("Not yet available: run services/inference/scripts/robustness_eval.py, then professor_report.py.", 12)));
            }
            else
            {
                var baselineGrid = BasicGrid();
                baselineGrid.Columns.Add(new DataGridTextColumn { Header = "METHOD", Binding = new System.Windows.Data.Binding(nameof(BaselineMetric.Display)), Width = 270 });
                baselineGrid.Columns.Add(new DataGridTextColumn { Header = "LV CAVITY", Binding = new System.Windows.Data.Binding(nameof(BaselineMetric.LVCavity)), Width = 200 });
                baselineGrid.Columns.Add(new DataGridTextColumn { Header = "MYOCARDIUM", Binding = new System.Windows.Data.Binding(nameof(BaselineMetric.Myocardium)), Width = 200 });
                baselineGrid.Columns.Add(new DataGridTextColumn { Header = "LEFT ATRIUM", Binding = new System.Windows.Data.Binding(nameof(BaselineMetric.LeftAtrium)), Width = 200 });
                baselineGrid.ItemsSource = report.Robustness.Baselines;
                page.Children.Add(baselineGrid);
                page.Children.Add(Txt("Mean Dice of the propagated frames with its 95% interval over patients; frames below Dice 0.80 / patients they come from. Scored against the in-between reference masks.", 12, false, _muted));

                page.Children.Add(new Border { Height = 18, Background = Brushes.Transparent });
                page.Children.Add(Txt("DEGRADED ANCHORS · TEST PATIENTS · AS A LESS EXACT ANNOTATOR WOULD DRAW THEM", 13, true, _muted));
                var degradedGrid = BasicGrid();
                degradedGrid.Columns.Add(new DataGridTextColumn { Header = "ANCHORS", Binding = new System.Windows.Data.Binding(nameof(DegradedMetric.Anchors)), Width = 290 });
                degradedGrid.Columns.Add(new DataGridTextColumn { Header = "STRUCTURE", Binding = new System.Windows.Data.Binding(nameof(DegradedMetric.Display)), Width = 130 });
                degradedGrid.Columns.Add(new DataGridTextColumn { Header = "ANCHOR DICE", Binding = new System.Windows.Data.Binding(nameof(DegradedMetric.AnchorDice)) { StringFormat = "0.000" }, Width = 110 });
                degradedGrid.Columns.Add(new DataGridTextColumn { Header = "MEAN DICE", Binding = new System.Windows.Data.Binding(nameof(DegradedMetric.MeanDice)) { StringFormat = "0.000" }, Width = 100 });
                degradedGrid.Columns.Add(new DataGridTextColumn { Header = "FLAGGED", Binding = new System.Windows.Data.Binding(nameof(DegradedMetric.FlaggedText)), Width = 160 });
                degradedGrid.Columns.Add(new DataGridTextColumn { Header = "DICE < 0.80 CAUGHT", Binding = new System.Windows.Data.Binding(nameof(DegradedMetric.CaughtText)), Width = 230 });
                degradedGrid.ItemsSource = report.Robustness.Degraded;
                page.Children.Add(degradedGrid);
                page.Children.Add(Txt("Anchor Dice compares simulated anchor edits against the reference masks. Review recall can fall when the anchors shift.", 12, false, _muted));
            }

            page.Children.Add(new Border { Height = 18, Background = Brushes.Transparent });
            page.Children.Add(Txt("EARLIER BASELINE · INDEPENDENT U-NET ON EVERY FRAME (R = 1 − U) · KEPT FOR COMPARISON", 13, true, _muted));
            var propagationGrid = BasicGrid();
            propagationGrid.Columns.Add(new DataGridTextColumn { Header = "STRUCTURE", Binding = new System.Windows.Data.Binding(nameof(PropagationMetric.Display)), Width = 150 });
            propagationGrid.Columns.Add(new DataGridTextColumn { Header = "FRAMES", Binding = new System.Windows.Data.Binding(nameof(PropagationMetric.Frames)), Width = 90 });
            propagationGrid.Columns.Add(new DataGridTextColumn { Header = "DICE MP4", Binding = new System.Windows.Data.Binding(nameof(PropagationMetric.VideoDiceMean)) { StringFormat = "0.000" }, Width = 100 });
            propagationGrid.Columns.Add(new DataGridTextColumn { Header = "DICE NIFTI", Binding = new System.Windows.Data.Binding(nameof(PropagationMetric.NiftiDiceMean)) { StringFormat = "0.000" }, Width = 110 });
            propagationGrid.Columns.Add(new DataGridTextColumn { Header = "MP4 DICE < 0.80", Binding = new System.Windows.Data.Binding(nameof(PropagationMetric.BadFrames)), Width = 128 });
            propagationGrid.Columns.Add(new DataGridTextColumn { Header = "MP4 MEAN U", Binding = new System.Windows.Data.Binding(nameof(PropagationMetric.MeanUncertainty)) { StringFormat = "0.000" }, Width = 102 });
            propagationGrid.Columns.Add(new DataGridTextColumn { Header = "MP4 MEAN R", Binding = new System.Windows.Data.Binding(nameof(PropagationMetric.MeanReliability)) { StringFormat = "0.000" }, Width = 102 });
            propagationGrid.Columns.Add(new DataGridTextColumn { Header = "MP4 FLAGGED AT TUNED CUTOFF", Binding = new System.Windows.Data.Binding(nameof(PropagationMetric.FlaggedText)), Width = 238 });
            propagationGrid.Columns.Add(new DataGridTextColumn { Header = "MP4 FLAGGED AT 0.80", Binding = new System.Windows.Data.Binding(nameof(PropagationMetric.FlaggedAtDefaultText)), Width = 156 });
            propagationGrid.ItemsSource = report.PropagationMetrics;
            page.Children.Add(propagationGrid);
            page.Children.Add(Txt($"Test coverage: {report.Dataset.TestPatients} patients · {report.Dataset.TestLoops} loops · {report.Dataset.TestFrames} frames. Each structure has {report.Dataset.PropagatedFramesPerStructure} non-anchor frames.", 12));
            page.Children.Add(Txt("Flagged frames use each structure's threshold selected on validation patients 401-450 (table below). In this mode R never reaches 0.80, so the old default flags every frame.", 12, false, _muted));
            page.Children.Add(Txt("Observation: MP4 and original NIfTI mean Dice differ by less than 0.001 for every structure.", 12, false, _green));

            page.Children.Add(new Border { Height = 18, Background = Brushes.Transparent });
            page.Children.Add(Txt("RELIABILITY CALIBRATION · INDEPENDENT U-NET · NIFTI · VALIDATION-SELECTED, TEST-CHECKED", 13, true, _muted));
            page.Children.Add(CalibrationGrid(report.Calibration));
            page.Children.Add(Card(Stack(
                Txt("Why the current method scores by agreement", 13, true, _orange),
                Txt("The independent U-Net provides uncertainty but no forward/backward agreement, so R = 1 - U barely separates good from bad frames. Even at the validation-selected thresholds, most myocardium and about half of left-atrium frames are sent to review.", 12),
                Txt("Reliability R is a triage score; it is not the Dice overlap metric.", 12, true))));

            page.Children.Add(Txt("END-TO-END REVIEWED EXAMPLE · NOT A DATASET AGGREGATE", 13, true, _muted));
            page.Children.Add(Card(Stack(
                Txt(report.ReviewDemo.Scope, 12, false, _muted),
                Txt($"Mean Dice {report.ReviewDemo.MeanDiceBeforeReview:0.000} before review → {report.ReviewDemo.MeanDiceAfterReview:0.000} after review (+{report.ReviewDemo.MeanDiceImprovement:0.000})", 17, true),
                Txt($"{report.ReviewDemo.FlaggedFrames} / {report.ReviewDemo.PropagatedFrames} propagated frames flagged · mean propagation {report.ReviewDemo.MeanPropagationSeconds:0.00} s", 12))));

            if (path is not null)
            {
                var examplesDirectory = Path.Combine(Path.GetDirectoryName(path)!, "examples");
                var examples = new UniformGrid { Columns = 3 };
                foreach (var rank in new[] { "best", "median", "worst" })
                {
                    var imagePath = Directory.Exists(examplesDirectory)
                        ? Directory.GetFiles(examplesDirectory, $"{rank}_*_strip.png").SingleOrDefault()
                        : null;
                    if (imagePath is null) continue;
                    examples.Children.Add(Card(Stack(
                        Txt($"{char.ToUpperInvariant(rank[0])}{rank[1..]} test loop", 13, true),
                        new Image { Source = ImageFromPng(File.ReadAllBytes(imagePath)), Height = 180, Stretch = Stretch.Uniform },
                        Txt(Path.GetFileNameWithoutExtension(imagePath).Replace('_', ' '), 11, false, _muted))));
                }
                if (examples.Children.Count > 0)
                {
                    page.Children.Add(Txt("VISUAL EXAMPLES · EXPLAIN THE AGGREGATE RESULTS", 13, true, _muted));
                    page.Children.Add(examples);
                }
            }

            page.Children.Add(Txt("EVIDENCE", 13, true, _muted));
            page.Children.Add(Card(Stack(
                Txt("Full report: outputs/professor_report/evaluation_report.md", 12),
                Txt("Demo script: outputs/professor_report/demo_script.md", 12),
                Txt("WhatsApp summary: outputs/professor_report/whatsapp_summary.txt", 12),
                Txt("Shareable ZIP: outputs/professor_report/EchoWave_professor_material.zip", 12),
                Txt("Visual examples: outputs/video_eval/overlays (best, median, worst)", 12),
                Txt("Regenerate: python services/inference/scripts/professor_report.py", 12, false, _muted))));
        }

        SetContent(Shell(_currentUser?.DisplayName ?? "Manager", "Manager", page,
            ("Datasets & tasks", ShowManagerDatasets),
            ("Annotator accounts", ShowManagerAccounts),
            ("Model evaluation", ShowEvaluationReport),
            ("Settings", ShowManagerSettings),
            ("Sign out", ShowSignIn)));
    }

    private DataGrid CalibrationGrid(IReadOnlyList<CalibrationMetric> metrics)
    {
        var grid = BasicGrid();
        grid.Columns.Add(new DataGridTextColumn { Header = "STRUCTURE", Binding = new System.Windows.Data.Binding(nameof(CalibrationMetric.Display)), Width = 160 });
        grid.Columns.Add(new DataGridTextColumn { Header = "THRESHOLD", Binding = new System.Windows.Data.Binding(nameof(CalibrationMetric.Threshold)) { StringFormat = "0.000" }, Width = 110 });
        grid.Columns.Add(new DataGridTextColumn { Header = "BAD TEST FRAMES CAUGHT", Binding = new System.Windows.Data.Binding(nameof(CalibrationMetric.CaughtText)), Width = 210 });
        grid.Columns.Add(new DataGridTextColumn { Header = "TEST FRAMES FLAGGED", Binding = new System.Windows.Data.Binding(nameof(CalibrationMetric.FlaggedText)), Width = 190 });
        grid.Columns.Add(new DataGridTextColumn { Header = "FLAGGED AT 0.80", Binding = new System.Windows.Data.Binding(nameof(CalibrationMetric.FlaggedAtDefaultText)), Width = 140 });
        grid.ItemsSource = metrics;
        return grid;
    }

    private static string? FindProfessorEvaluationSummary()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var directory = new DirectoryInfo(start);
            for (var depth = 0; directory is not null && depth < 10; depth++, directory = directory.Parent)
            {
                var candidate = Path.Combine(directory.FullName, "outputs", "professor_report", "evaluation_summary.json");
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    private async void ShowCreateTask()
    {
        try
        {
            var datasets = await _api.GetDatasetsAsync();
            var users = await _api.GetUsersAsync();
            _currentScreen = "CreateTask";
            var page = Page("New annotation task", "Choose the cine loops, target structure and assignees.");
            var fields = new StackPanel();
            var dataset = new ComboBox { ItemsSource = datasets, DisplayMemberPath = nameof(DatasetView.Name), SelectedIndex = 0 };
            var newDataset = new TextBox();
            var task = new TextBox();
            var structure = new ComboBox { ItemsSource = new[] { "LVCavity", "Myocardium", "LeftAtrium" }, SelectedIndex = 0 };
            var annotator = new ComboBox { ItemsSource = users.Where(user => !user.IsSuspended && user.Role == UserRole.Annotator).ToList(), DisplayMemberPath = nameof(UserView.DisplayName), SelectedIndex = 0 };
            var reviewer = new ComboBox { ItemsSource = users.Where(user => !user.IsSuspended && user.Role == UserRole.ExpertReviewer).ToList(), DisplayMemberPath = nameof(UserView.DisplayName), SelectedIndex = 0 };
            var threshold = new TextBox();
            foreach (var (label, field) in new (string, Control)[]
                     {
                         ("Existing dataset", dataset), ("New dataset name (optional)", newDataset), ("Task name", task),
                         ("Target structure", structure), ("Annotator", annotator), ("Expert reviewer", reviewer),
                         ("Reliability threshold override (optional)", threshold)
                     })
            {
                fields.Children.Add(Txt(label));
                field.Margin = new Thickness(0, 3, 0, 10);
                fields.Children.Add(field);
            }

            string[] paths = [];
            var uploaded = new Dictionary<string, Guid>();
            Guid? targetDataset = null;
            var progress = Txt("Choose one or more cine files.");
            var choose = Btn("Choose cine files", () =>
            {
                var picker = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Filter = "Cine files|*.nii;*.gz;*.mp4;*.avi;*.mpg;*.mpeg" };
                if (picker.ShowDialog(this) != true) return;
                paths = picker.FileNames;
                progress.Text = $"{paths.Length} cine files selected.";
            });
            var summary = Txt("Select a dataset and at least one cine file.", 12, false, _muted);
            var inspector = Stack(Txt("TASK SUMMARY", 11, true, _muted), summary, choose, progress);
            void UpdateSummary()
            {
                var datasetName = string.IsNullOrWhiteSpace(newDataset.Text)
                    ? (dataset.SelectedItem as DatasetView)?.Name ?? "Select a dataset"
                    : newDataset.Text.Trim();
                summary.Text = $"{datasetName}\n{paths.Length} cine loops · {structure.SelectedItem}\n" +
                    (string.IsNullOrWhiteSpace(threshold.Text) ? "Reliability cutoff · dataset default" : $"Reliability cutoff · {threshold.Text} override");
            }
            dataset.SelectionChanged += (_, _) => UpdateSummary();
            structure.SelectionChanged += (_, _) => UpdateSummary();
            newDataset.TextChanged += (_, _) => UpdateSummary();
            threshold.TextChanged += (_, _) => UpdateSummary();
            choose.Click += (_, _) => UpdateSummary();
            UpdateSummary();
            var create = Btn("Upload and assign", null, true);
            create.Click += async (_, _) =>
            {
                if (task.Text.Trim().Length == 0 || paths.Length == 0 || annotator.SelectedItem is not UserView a
                    || reviewer.SelectedItem is not UserView r || structure.SelectedItem is not string target
                    || (dataset.SelectedItem is null && string.IsNullOrWhiteSpace(newDataset.Text)))
                {
                    progress.Text = "Select a dataset, cine files and both users, then enter a task name.";
                    return;
                }
                double? cutoff = null;
                if (!string.IsNullOrWhiteSpace(threshold.Text))
                {
                    if (!double.TryParse(threshold.Text, out var value) || !(value > 0 && value < 1))
                    {
                        progress.Text = "Enter a threshold between 0 and 1.";
                        return;
                    }
                    cutoff = value;
                }
                create.IsEnabled = choose.IsEnabled = dataset.IsEnabled = newDataset.IsEnabled = false;
                try
                {
                    targetDataset ??= string.IsNullOrWhiteSpace(newDataset.Text)
                        ? (dataset.SelectedItem as DatasetView ?? throw new InvalidOperationException("Select a dataset.")).Id
                        : (await _api.CreateDatasetAsync(newDataset.Text.Trim())).Id;
                    foreach (var path in paths)
                    {
                        if (uploaded.ContainsKey(path)) continue;
                        progress.Text = $"Uploading {Path.GetFileName(path)}";
                        uploaded[path] = (await _api.UploadLoopAsync(targetDataset.Value, path)).Id;
                    }
                    await _api.CreateTaskAsync(targetDataset.Value, task.Text.Trim(), target, a.Id, r.Id, cutoff, uploaded.Values.ToArray());
                    ShowManagerDatasets();
                }
                catch (Exception error) when (error is ApiException or HttpRequestException or IOException or TaskCanceledException or InvalidOperationException)
                {
                    create.IsEnabled = true;
                    choose.IsEnabled = uploaded.Count == 0;
                    dataset.IsEnabled = newDataset.IsEnabled = targetDataset is null;
                    progress.Text = $"{uploaded.Count} of {paths.Length} loops uploaded. Retry to continue.";
                    ShowApiError(error);
                }
            };
            create.Margin = new Thickness(0, 16, 0, 0);
            inspector.Children.Add(create);
            inspector.Children.Add(Btn("Cancel", ShowManagerDatasets));
            page.Children.Add(WithInspector(Card(fields), inspector, 290));
            SetContent(Shell(_currentUser?.DisplayName ?? "Manager", "Manager", page,
                ("Datasets & tasks", ShowManagerDatasets), ("Sign out", SignOut)));
        }
        catch (Exception error) when (error is ApiException or HttpRequestException) { ShowApiError(error); }
    }

    private void ShowCreateTaskLegacy()
    {
        _currentScreen = "CreateTask";
        var p = Page("New annotation task", "Cardiac A4C · 22 loops available");
        p.Children.Add(Txt("1 · CINE LOOPS", 12, true, _muted));
        var loops = new StackPanel();
        foreach (var i in Enumerable.Range(1, 4))
        {
            var row = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
            row.Children.Add(new CheckBox { IsChecked = true, Margin = new Thickness(0, 0, 10, 0) });
            row.Children.Add(Txt($"loop_{i:000}    patient00{12 + i}.mpg", 13));
            row.Children.Add(Txt(i == 3 ? "20 frames · 3 anchors proposed" : "24 frames · 4 anchors proposed", 12, false, _muted));
            loops.Children.Add(row);
        }
        p.Children.Add(Card(loops));

        var form = GridWithColumns(1, 1);
        var annotation = new StackPanel();
        annotation.Children.Add(Txt("2 · ANNOTATION TYPE", 12, true, _muted));
        annotation.Children.Add(new RadioButton { Content = "Segmentation mask — region boundary, filled", IsChecked = true, Margin = new Thickness(0, 8, 0, 8) });
        annotation.Children.Add(new RadioButton { Content = "ROI box — coarse localisation only", Margin = new Thickness(0, 8, 0, 8) });
        var threshold = new StackPanel();
        threshold.Children.Add(Txt("2 · RELIABILITY THRESHOLD", 12, true, _muted));
        threshold.Children.Add(new RadioButton { Content = "Use the dataset default     0.80", IsChecked = true, Margin = new Thickness(0, 8, 0, 8) });
        threshold.Children.Add(new RadioButton { Content = "Override for this task", Margin = new Thickness(0, 8, 0, 8) });
        threshold.Children.Add(new TextBox { Text = "0.80", Width = 90, Height = 34 });
        AddTo(form, Card(annotation), 0);
        AddTo(form, Card(threshold), 1);
        p.Children.Add(form);

        p.Children.Add(Txt("3 · ASSIGNMENT", 12, true, _muted));
        var assigns = new UniformGrid { Columns = 3 };
        assigns.Children.Add(new ComboBox { ItemsSource = new[] { "L. Fatima", "R. Haque", "S. Islam" }, SelectedIndex = 0, Height = 36 });
        assigns.Children.Add(new ComboBox { ItemsSource = new[] { "N. More", "A. Rahman" }, SelectedIndex = 0, Height = 36 });
        assigns.Children.Add(new DatePicker { SelectedDate = DateTime.Today.AddDays(14), Height = 36 });
        p.Children.Add(assigns);
        p.Children.Add(new Border { Height = 18, Background = Brushes.Transparent });
        p.Children.Add(Btn("Create and assign", () =>
        {
            DemoData.Tasks.Add(new TaskRow("New task — segmentation mask", "task_new", "L. Fatima", "N. More", "0.80", "In progress", "0 of 4 loops approved"));
            MessageBox.Show("Task created and assigned to L. Fatima.", "EchoWave", MessageBoxButton.OK, MessageBoxImage.Information);
            ShowManagerDatasets();
        }, true));
        SetContent(Shell("A. Karim", "Manager", p,
            ("Datasets & tasks", ShowManagerDatasets),
            ("Annotator accounts", ShowManagerAccounts),
            ("Model evaluation", ShowEvaluationReport),
            ("Settings", ShowManagerSettings),
            ("Sign out", ShowSignIn)));
    }

    // ---------- Annotator screens ----------

    private async void ShowAnnotatorTasks()
    {
        IReadOnlyList<TaskView> tasks;
        var loops = new List<LoopView>();
        try
        {
            tasks = await _api.GetTasksAsync();
            foreach (var loopId in tasks.SelectMany(task => task.LoopIds).Distinct())
                loops.Add(await _api.GetLoopAsync(loopId));
        }
        catch (Exception error) when (error is ApiException or HttpRequestException)
        {
            ShowApiError(error);
            return;
        }

        _currentScreen = "AnnotatorTasks";
        var p = Page("My tasks", $"{tasks.Count} tasks · {loops.Count} assigned cine loops");
        var loopsById = loops.ToDictionary(loop => loop.Id);
        var cards = new UniformGrid { Columns = 2 };
        foreach (var task in tasks)
        {
            var taskLoops = task.LoopIds.Where(loopsById.ContainsKey).Select(id => loopsById[id]).ToList();
            var card = Stack(
                Txt(task.Name, 16, true),
                Txt($"{task.AnnotationType} · {taskLoops.Count} loops · threshold {task.EffectiveThreshold:0.00}" +
                    (task.DueDate is null ? "" : $" · due {task.DueDate:dd MMM}"), 12, false, _muted),
                Status(task.Status));
            if (taskLoops.Count > 0)
            {
                // Open the first loop the annotator can still work on; a submitted or approved loop is only viewed.
                var nextLoop = taskLoops.FirstOrDefault(loop => AnnotatorCanEdit(loop.Status));
                var openLoop = nextLoop ?? taskLoops[0];
                card.Children.Add(Btn(nextLoop is null ? $"View {openLoop.Name} (read-only)" : $"Open {openLoop.Name}",
                    () => OpenAnnotatorLoop(task, openLoop), nextLoop is not null));
            }
            cards.Children.Add(Card(card));
        }
        p.Children.Add(cards);

        p.Children.Add(Txt("ASSIGNED CINE LOOPS", 12, true, _muted));
        var rows = tasks.SelectMany(task => task.LoopIds
            .Where(loopsById.ContainsKey)
            .Select(id => (Task: task, Loop: loopsById[id])))
            .Select(item => new LoopDashboardRow(
                item.Loop.Id,
                item.Task.Name,
                item.Loop.Name,
                $"{item.Loop.Anchors.Count} anchors · {item.Loop.FrameCount} frames",
                item.Loop.LatestVersion > 0 ? $"v{item.Loop.LatestVersion}" : "working",
                item.Loop.Status,
                item.Loop.Status is "Approved" or "UnderReview" ? "View" : "Open"))
            .ToList();

        var grid = BasicGrid();
        grid.Columns.Add(new DataGridTextColumn { Header = "TASK", Binding = new System.Windows.Data.Binding(nameof(LoopDashboardRow.Task)), Width = 1.4 * 120 });
        grid.Columns.Add(new DataGridTextColumn { Header = "LOOP", Binding = new System.Windows.Data.Binding(nameof(LoopDashboardRow.Loop)), Width = 1.5 * 120 });
        grid.Columns.Add(new DataGridTextColumn { Header = "PROGRESS", Binding = new System.Windows.Data.Binding(nameof(LoopDashboardRow.Progress)), Width = 1.8 * 120 });
        grid.Columns.Add(new DataGridTextColumn { Header = "VERSION", Binding = new System.Windows.Data.Binding(nameof(LoopDashboardRow.Version)), Width = 90 });
        grid.Columns.Add(StatusColumn(nameof(LoopDashboardRow.Status), 1.2 * 120));
        grid.Columns.Add(new DataGridTextColumn { Header = "ACTION", Binding = new System.Windows.Data.Binding(nameof(LoopDashboardRow.Action)), Width = 90 });
        grid.ItemsSource = rows;
        var loopTitle = Txt("Select a cine loop", 16, true);
        var loopDetails = Txt("Choose a loop to see its progress and available action.", 12, false, _muted);
        var returnReason = Txt("", 12, false, _orange);
        void OpenSelection()
        {
            if (grid.SelectedItem is not LoopDashboardRow row) return;
            var task = tasks.First(item => item.LoopIds.Contains(row.Id));
            OpenAnnotatorLoop(task, loopsById[row.Id]);
        }
        var open = Btn("Open cine loop", OpenSelection, true);
        open.IsEnabled = false;
        var inspector = Stack(Txt("SELECTED LOOP", 11, true, _muted), loopTitle, loopDetails, returnReason, open);
        open.Margin = new Thickness(0, 14, 0, 0);
        grid.SelectionChanged += async (_, _) =>
        {
            var row = grid.SelectedItem as LoopDashboardRow;
            open.IsEnabled = row is not null;
            loopTitle.Text = row?.Loop ?? "Select a cine loop";
            loopDetails.Text = row is null ? "Choose a loop to see its progress and available action." :
                $"{row.Task}\n{row.Progress}\n{row.Version} · {row.Status}";
            returnReason.Text = "";
            open.Content = row?.Status switch
            {
                "UnderReview" or "Approved" => "View cine loop",
                "ReturnedForCorrection" => "Open for correction",
                _ => "Open cine loop"
            };
            if (row?.Status != "ReturnedForCorrection") return;
            try
            {
                var latest = (await _api.GetReturnsAsync(row.Id)).OrderByDescending(item => item.Version).FirstOrDefault();
                if (Equals(grid.SelectedItem, row) && latest is not null)
                    returnReason.Text = $"Reviewer’s return reason\n{latest.Reason}";
            }
            catch (Exception error) when (error is ApiException or HttpRequestException)
            {
                if (Equals(grid.SelectedItem, row)) returnReason.Text = "Could not load the return reason.";
            }
        };
        grid.MouseDoubleClick += (_, _) => OpenSelection();
        grid.MinHeight = 320;
        p.Children.Add(WithInspector(grid, inspector));

        SetContent(Shell(_currentUser?.DisplayName ?? "Annotator", "Annotator", p,
            ("My tasks", ShowAnnotatorTasks),
            ("Open annotation workspace", ShowWorkspace),
            ("Quality check & submit", ShowQualityCheck),
            ("Sign out", SignOut)));
    }

    // Not started and returned loops are opened (they become In progress); In progress is edited directly.
    private static bool AnnotatorCanEdit(string status) => status is "NotStarted" or "InProgress" or "ReturnedForCorrection";

    private static string ReadOnlyReason(string status) => status switch
    {
        "UnderReview" => "Read-only: this loop was submitted and is with the Expert Reviewer. You can edit it again if the reviewer returns it.",
        "Approved" => "Read-only: this loop is approved and locked.",
        _ => $"Read-only: a loop can be edited only while it is in progress (it is {status}).",
    };

    private async void OpenAnnotatorLoop(TaskView task, LoopView loop)
    {
        try
        {
            _currentTask = task;
            _currentLoop = loop.Status is "NotStarted" or "ReturnedForCorrection"
                ? await _api.OpenLoopAsync(loop.Id)
                : loop;
            // Opening a loop for the first time saves the AI's proposed anchors (DECISIONS 36). An older loop in progress
            // without anchors asks for the proposal here.
            if (_currentLoop.Status == "InProgress" && _currentLoop.Anchors.Count < 2)
            {
                try
                {
                    var proposal = await _api.GetAnchorSuggestionsAsync(_currentLoop.Id);
                    _currentLoop = await _api.SaveAnchorsAsync(_currentLoop.Id, proposal.Proposed.ToArray());
                }
                catch (ApiException) { /* the Annotator can add anchors by hand */ }
            }
            _anchorFrames.Clear();
            foreach (var anchor in _currentLoop.Anchors) _anchorFrames.Add(anchor);
            _currentFrame = _anchorFrames.Count > 0 ? _anchorFrames.Min() : 0;
            _annotatedAnchorFrames.Clear();
            ShowWorkspace();
        }
        catch (Exception error) when (error is ApiException or HttpRequestException)
        {
            ShowApiError(error);
        }
    }

    private async void ShowWorkspace()
    {
        if (_currentLoop is null || _currentTask is null)
        {
            MessageBox.Show("Choose a cine loop from My tasks first.", "EchoWave", MessageBoxButton.OK, MessageBoxImage.Information);
            ShowAnnotatorTasks();
            return;
        }

        ImageSource frameImage;
        ImageSource? maskImage = null;
        _loadedMaskPng = null;
        try
        {
            _currentLoop = await _api.GetLoopAsync(_currentLoop.Id);
            _currentFrame = Math.Clamp(_currentFrame, 0, _currentLoop.FrameCount - 1);
            _anchorFrames.Clear();
            _anchorFrames.UnionWith(_currentLoop.Anchors); // the saved anchors, wherever they are
            _currentFrames = await _api.GetFramesAsync(_currentLoop.Id);
            _annotatedAnchorFrames.Clear();
            foreach (var frame in _currentFrames.Where(frame => _anchorFrames.Contains(frame.Index) && frame.Mask is not null))
                _annotatedAnchorFrames.Add(frame.Index);
            frameImage = ImageFromPng(await _api.GetFrameImageAsync(_currentLoop.Id, _currentFrame));
            if (_currentFrames.FirstOrDefault(frame => frame.Index == _currentFrame)?.Mask is not null)
            {
                var mask = await _api.TryGetFrameMaskAsync(_currentLoop.Id, _currentFrame);
                if (mask is not null)
                {
                    _loadedMaskPng = mask;
                    maskImage = ImageFromPng(mask);
                }
            }
        }
        catch (Exception error) when (error is ApiException or HttpRequestException)
        {
            ShowApiError(error);
            return;
        }

        var frameCount = _currentLoop.FrameCount;
        var canEdit = _currentLoop.Status == "InProgress";
        _currentScreen = "Workspace";
        var root = new Grid { Background = Brushes.White };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(52) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(62) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(96) });

        AddTo(root, Header(_currentUser?.DisplayName ?? "Annotator", "Annotator"), 0, 0);

        var info = new Grid { Margin = new Thickness(18, 8, 18, 8) };
        info.ColumnDefinitions.Add(new ColumnDefinition());
        info.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var heading = new DockPanel();
        var back = Btn("‹", () =>
        {
            if (_workspaceInk is { Strokes.Count: > 0 } && MessageBox.Show(
                    "Leave this frame and discard the unsaved drawing?", "EchoWave", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            ShowAnnotatorTasks();
        }, height: 34);
        back.ToolTip = "Back to My tasks";
        back.Margin = new Thickness(0, 0, 10, 0);
        DockPanel.SetDock(back, Dock.Left);
        heading.Children.Add(back);
        heading.Children.Add(Stack(
            Txt($"{_currentLoop.Name} · annotate anchor frames", 16, true),
            Txt($"{_currentTask.Name} · {_currentTask.AnnotationType} · {frameCount} frames · {_currentLoop.Status}", 12, false, _muted)
        ));
        AddTo(info, heading, 0);
        AddTo(info, Txt($"Anchors annotated   {_annotatedAnchorFrames.Count} / {_anchorFrames.Count}", 13, true), 1);
        AddTo(root, new Border { Child = info, BorderBrush = _border, BorderThickness = new Thickness(0, 0, 0, 1) }, 0, 1);

        var main = new Grid();
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54) });
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(320) });

        var canvasHost = new Grid { Background = _dark };
        canvasHost.Children.Add(new Image { Stretch = Stretch.Uniform, Source = frameImage, Margin = new Thickness(12) });
        if (maskImage is not null)
            canvasHost.Children.Add(new Image { Stretch = Stretch.Uniform, Source = maskImage, Margin = new Thickness(12), Opacity = .32, IsHitTestVisible = false });
        var ink = new InkCanvas
        {
            Background = Brushes.Transparent,
            EditingMode = canEdit ? InkCanvasEditingMode.Ink : InkCanvasEditingMode.None,
            ClipToBounds = true,
            Cursor = Cursors.Pen,
            DefaultDrawingAttributes = new DrawingAttributes { Color = Color.FromRgb(117, 226, 193), Width = 12, Height = 12, IgnorePressure = true }
        };
        _workspaceInk = ink;
        canvasHost.Children.Add(ink);

        var frameLabel = Txt($"frame {_currentFrame:00} of {frameCount - 1:00}\n{FrameStateText(_currentFrame)}", 12, true, Brushes.White);
        frameLabel.Margin = new Thickness(18);
        frameLabel.IsHitTestVisible = false;
        canvasHost.Children.Add(frameLabel);

        var legend = Txt("━━ Your mask", 12, false, ColorBrush("#75E2C1"));
        legend.HorizontalAlignment = HorizontalAlignment.Right;
        legend.VerticalAlignment = VerticalAlignment.Top;
        legend.Margin = new Thickness(0, 18, 18, 0);
        legend.IsHitTestVisible = false;
        canvasHost.Children.Add(legend);

        var toolbar = new StackPanel { Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(5, 8, 5, 0) };
        toolbar.Children.Add(Btn("✎", () => ink.EditingMode = InkCanvasEditingMode.Ink, true, 42));
        toolbar.Children.Add(new Border { Height = 6, Background = Brushes.Transparent });
        toolbar.Children.Add(Btn("⌫", () => ink.Strokes.Clear(), false, 42));
        toolbar.Children.Add(new Border { Height = 6, Background = Brushes.Transparent });
        toolbar.Children.Add(Btn("↔", () => ink.EditingMode = InkCanvasEditingMode.Select, false, 42));
        toolbar.Children.Add(new Border { Height = 6, Background = Brushes.Transparent });
        toolbar.Children.Add(Btn("+", () => SetWorkspaceZoom(canvasHost, _workspaceZoom + .25), false, 42));
        toolbar.Children.Add(new Border { Height = 6, Background = Brushes.Transparent });
        toolbar.Children.Add(Btn("−", () => SetWorkspaceZoom(canvasHost, _workspaceZoom - .25), false, 42));
        toolbar.Children.Add(new Border { Height = 6, Background = Brushes.Transparent });
        toolbar.Children.Add(Btn("Fit", () => SetWorkspaceZoom(canvasHost, 1.0), false, 42));
        foreach (var tool in toolbar.Children.OfType<Button>())
        {
            tool.Padding = new Thickness(0);
            tool.Height = 36;
        }
        foreach (var tool in toolbar.Children.OfType<Button>().Take(3))
        {
            tool.IsEnabled = canEdit;
            if (!canEdit)
            {
                tool.ToolTip = ReadOnlyReason(_currentLoop.Status);
                ToolTipService.SetShowOnDisabled(tool, true);
            }
        }
        AddTo(main, new Border { Child = toolbar, Background = _panel, BorderBrush = _border, BorderThickness = new Thickness(0, 0, 1, 0) }, 0);
        SetWorkspaceZoom(canvasHost, _workspaceZoom);
        var imageScroll = new ScrollViewer
        {
            Content = canvasHost,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            PanningMode = PanningMode.Both,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Background = _dark
        };
        imageScroll.PreviewMouseWheel += (_, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            SetWorkspaceZoom(canvasHost, _workspaceZoom + (e.Delta > 0 ? .25 : -.25));
            e.Handled = true;
        };
        AddTo(main, imageScroll, 1);

        var side = new StackPanel { Margin = new Thickness(20) };
        if (!canEdit)
        {
            var notice = Txt(ReadOnlyReason(_currentLoop.Status), 12, true, _orange);
            notice.TextWrapping = TextWrapping.Wrap;
            side.Children.Add(new Border
            {
                Child = notice,
                BorderBrush = _orange,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 14)
            });
        }
        side.Children.Add(Txt($"CURRENT FRAME · {_currentFrame:00}", 14, true, _muted));
        side.Children.Add(Txt(maskImage is null ? "Unsaved" : "Saved mask loaded", 11, false, maskImage is null ? _orange : _green));
        side.Children.Add(Txt("Changes are saved automatically when you change frames.", 11, false, _muted));
        var penHint = Txt("Trace a closed outline to fill the area inside it. For the myocardium, trace the outer and then the inner edge.", 11, false, _muted);
        penHint.TextWrapping = TextWrapping.Wrap;
        side.Children.Add(penHint);
        var addAnchor = Btn(_anchorFrames.Contains(_currentFrame) ? "Anchor frame" : "Add as anchor", () => AddCurrentAsAnchor(), true, 38);
        addAnchor.IsEnabled = canEdit && !_anchorFrames.Contains(_currentFrame);
        side.Children.Add(addAnchor);
        var removeAnchor = Btn("Remove anchor", () => RemoveCurrentAnchor(), false, 38);
        removeAnchor.Margin = new Thickness(0, 8, 0, 0);
        removeAnchor.IsEnabled = canEdit && _anchorFrames.Contains(_currentFrame) && _anchorFrames.Count > 2;
        if (canEdit && _anchorFrames.Contains(_currentFrame) && _anchorFrames.Count <= 2)
        {
            removeAnchor.ToolTip = "A loop needs at least 2 anchors. Add another one first.";
            ToolTipService.SetShowOnDisabled(removeAnchor, true);
        }
        side.Children.Add(removeAnchor);

        side.Children.Add(new Border { Height = 18, Background = Brushes.Transparent });
        side.Children.Add(Txt($"ANCHOR FRAMES · {_anchorFrames.Count}", 13, true, _muted));
        if (_currentLoop.Status == "InProgress")
        {
            side.Children.Add(Txt("The AI placed these anchors so they split the video's motion into equal parts. Add or remove any (at least 2). Frames before the first and after the last anchor are filled in from one side.", 11, false, _muted));
            side.Children.Add(Btn("Use the AI's anchors again", SuggestAnchors));
        }
        foreach (var frame in _anchorFrames.OrderBy(x => x))
        {
            var row = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var status = _annotatedAnchorFrames.Contains(frame) ? "Annotated" : "Awaiting annotation";
            var stateColor = _annotatedAnchorFrames.Contains(frame) ? _green : _orange;
            AddTo(row, Stack(Txt($"frame {frame:00}", 13, true), Txt(status + (frame == _currentFrame ? " · current" : ""), 11, false, stateColor)), 0);
            var action = _annotatedAnchorFrames.Contains(frame)
                ? Btn(frame == _currentFrame ? "Editing" : "Go to", () => SelectFrame(frame), false, 32)
                : Btn("Annotate", () => SelectFrame(frame), true, 32);
            action.IsEnabled = frame != _currentFrame || !_annotatedAnchorFrames.Contains(frame);
            AddTo(row, action, 1);
            side.Children.Add(Card(row, 9));
        }

        side.Children.Add(Txt("BEFORE PROPAGATION CAN RUN", 13, true, _muted));
        side.Children.Add(Txt("✓ At least 2 anchors selected", 12, false, _green));
        var allAnnotated = _anchorFrames.All(f => _annotatedAnchorFrames.Contains(f));
        side.Children.Add(Txt(allAnnotated ? "✓ Every anchor annotated" : $"ⓘ Every anchor annotated — {_annotatedAnchorFrames.Count} of {_anchorFrames.Count}", 12, false, allAnnotated ? _green : _orange));
        side.Children.Add(new Border { Height = 8, Background = Brushes.Transparent });
        var save = Btn("Save annotation", () => SaveCurrentAnnotation(), true);
        save.IsEnabled = canEdit && _anchorFrames.Contains(_currentFrame);
        side.Children.Add(save);
        var propagate = Btn("Run propagation", RunPropagation, true, 42);
        propagate.IsEnabled = canEdit && allAnnotated;
        propagate.Margin = new Thickness(0, 8, 0, 0);
        side.Children.Add(propagate);
        if (!allAnnotated)
            side.Children.Add(Txt("Complete every selected anchor before propagation can run.", 11, false, _orange));

        AddTo(main, new Border { Child = new ScrollViewer { Content = side }, BorderBrush = _border, BorderThickness = new Thickness(1, 0, 0, 0) }, 2);
        AddTo(root, main, 0, 2);

        var bottom = new Grid { Margin = new Thickness(18, 10, 18, 8) };
        bottom.ColumnDefinitions.Add(new ColumnDefinition());
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bottom.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        bottom.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        bottom.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var frames = new StackPanel { Orientation = Orientation.Horizontal };
        var timeline = new ScrollViewer { Content = frames, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        for (var index = 0; index < frameCount; index++)
        {
            var frame = index;
            var anchor = _anchorFrames.Contains(frame);
            var painted = _annotatedAnchorFrames.Contains(frame);
            var current = frame == _currentFrame;
            var marker = new System.Windows.Shapes.Rectangle
            {
                Width = 27, Height = anchor || current ? 13 : 6,
                Fill = current ? _blue : painted ? _dark : anchor ? Brushes.White : _border,
                Stroke = anchor && !painted && !current ? _orange : Brushes.Transparent,
                StrokeDashArray = new DoubleCollection { 2, 2 }
            };
            var button = Btn("", () => SelectFrame(frame), height: 32);
            button.Content = Stack(marker, Txt($"{frame:00}", 10, current, current ? _blue : _muted));
            button.Padding = new Thickness(0);
            button.BorderThickness = new Thickness(0);
            button.ToolTip = current ? "Current frame" : anchor ? (painted ? "Annotated anchor" : "Anchor awaiting mask") : "Ordinary frame";
            button.Margin = new Thickness(0, 0, 5, 0);
            frames.Children.Add(button);
            if (current) button.Loaded += (_, _) => button.BringIntoView();
        }
        Grid.SetColumnSpan(timeline, 2);
        AddTo(bottom, timeline, 0);
        var slider = new Slider { Minimum = 0, Maximum = frameCount - 1, Value = _currentFrame };
        slider.ValueChanged += (_, _) => SelectFrame((int)Math.Round(slider.Value));
        _workspaceSlider = slider;
        AddTo(bottom, slider, 0, 1);
        AddTo(bottom, Txt($"Frame {_currentFrame:00} / {frameCount - 1:00}", 12, true, _muted), 1, 1);
        AddTo(bottom, Txt("Blue · current    Dark · annotated anchor    Dashed amber · anchor awaiting mask    Gray · ordinary frame", 11, false, _muted), 0, 2);
        AddTo(root, bottom, 0, 3);

        SetContent(root);
    }

    private void SetWorkspaceZoom(FrameworkElement canvas, double zoom)
    {
        _workspaceZoom = Math.Clamp(zoom, 1.0, 4.0);
        canvas.LayoutTransform = new ScaleTransform(_workspaceZoom, _workspaceZoom);
    }

    private string FrameStateText(int frame)
    {
        if (_anchorFrames.Contains(frame) && _annotatedAnchorFrames.Contains(frame)) return "anchor · annotated by you";
        if (_anchorFrames.Contains(frame)) return "anchor · awaiting annotation";
        if (_propagationComplete) return "propagated annotation available";
        return "ordinary frame · no annotation yet";
    }

    private async void SelectFrame(int frame)
    {
        if (_isChangingFrame) return;
        var maximum = Math.Max(0, (_currentLoop?.FrameCount ?? 24) - 1);
        var target = Math.Clamp(frame, 0, maximum);
        if (target == _currentFrame) return;

        _isChangingFrame = true;
        try
        {
            if (_workspaceInk is { Strokes.Count: > 0 })
            {
                if (!_anchorFrames.Contains(_currentFrame))
                {
                    MessageBox.Show("Add this frame as an anchor before leaving it, or clear the drawing.", "EchoWave", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                if (!await SaveCurrentAnnotationAsync(showConfirmation: false)) return;
            }

            _currentFrame = target;
            ShowWorkspace();
        }
        finally
        {
            _isChangingFrame = false;
        }
    }

    private async void AddCurrentAsAnchor()
    {
        if (!_anchorFrames.Add(_currentFrame)) return;
        await SaveAnchorSetAsync();
    }

    private async void SuggestAnchors()
    {
        if (_currentLoop is not { } loop) return;
        if (_workspaceInk is { Strokes.Count: > 0 })
        {
            MessageBox.Show("Save or clear your current drawing before changing anchors.", "EchoWave");
            return;
        }
        try
        {
            var suggestion = await _api.GetAnchorSuggestionsAsync(loop.Id);
            var proposed = suggestion.Proposed.Order().ToArray();
            if (_currentLoop?.Id != loop.Id) return;
            if (proposed.SequenceEqual(loop.Anchors.Order()))
            {
                MessageBox.Show($"The anchors are already the AI's: frames {string.Join(", ", proposed)}.", "EchoWave");
                return;
            }
            if (MessageBox.Show($"Use the AI's anchors, frames {string.Join(", ", proposed)}, instead of frames {string.Join(", ", loop.Anchors.Order())}? " +
                    "Masks you drew stay saved; frames that stop being anchors are filled in by the AI.",
                    "EchoWave", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            _currentLoop = await _api.SaveAnchorsAsync(loop.Id, proposed);
            _anchorFrames.Clear();
            _anchorFrames.UnionWith(_currentLoop.Anchors);
            ShowWorkspace();
        }
        catch (Exception error) when (error is ApiException or HttpRequestException) { ShowApiError(error); }
    }

    private async void RemoveCurrentAnchor()
    {
        if (_currentLoop is null || !_anchorFrames.Contains(_currentFrame)) return;
        if (_anchorFrames.Count <= 2)
        {
            MessageBox.Show("A loop needs at least 2 anchors. Add another one before removing this one.", "EchoWave");
            return;
        }
        _anchorFrames.Remove(_currentFrame);
        _annotatedAnchorFrames.Remove(_currentFrame);
        if (_anchorFrames.Count < 2) _propagationComplete = false;
        await SaveAnchorSetAsync();
    }

    private async Task SaveAnchorSetAsync()
    {
        if (_currentLoop is null) return;
        try
        {
            _currentLoop = await _api.SaveAnchorsAsync(_currentLoop.Id, _anchorFrames.OrderBy(frame => frame).ToArray());
            ShowWorkspace();
        }
        catch (Exception error) when (error is ApiException or HttpRequestException)
        {
            ShowApiError(error);
        }
    }

    private async void SaveCurrentAnnotation()
    {
        if (await SaveCurrentAnnotationAsync(showConfirmation: true))
            ShowWorkspace();
    }

    private async Task<bool> SaveCurrentAnnotationAsync(bool showConfirmation)
    {
        if (_currentLoop is null || _workspaceInk is null || !_anchorFrames.Contains(_currentFrame))
        {
            MessageBox.Show("Only selected anchor frames are manually annotated in this workflow.", "EchoWave", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        if (_workspaceInk.Strokes.Count == 0)
        {
            MessageBox.Show("Draw the structure on the frame before saving. The translucent overlay is the previously saved mask.", "EchoWave", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        try
        {
            var drawn = RenderMaskPng(_workspaceInk, _currentLoop.Width, _currentLoop.Height);
            var png = _loadedMaskPng is null
                ? drawn
                : MergeBinaryMasks(_loadedMaskPng, drawn, _currentLoop.Width, _currentLoop.Height);
            var saved = await _api.SaveMaskAsync(_currentLoop.Id, _currentFrame, png);
            _loadedMaskPng = png;
            _annotatedAnchorFrames.Add(_currentFrame);
            if (showConfirmation)
                MessageBox.Show($"Frame {_currentFrame:00} was saved as mask revision {saved.RevisionNo}.", "EchoWave", MessageBoxButton.OK, MessageBoxImage.Information);
            return true;
        }
        catch (Exception error) when (error is ApiException or HttpRequestException or InvalidOperationException)
        {
            ShowApiError(error);
            return false;
        }
    }

    // A stroke whose end comes back near its start (within a quarter of its size, at least 20 px) is an outline.
    private static bool IsClosedOutline(IReadOnlyList<Point> points)
    {
        if (points.Count < 8) return false;
        var size = Math.Max(points.Max(p => p.X) - points.Min(p => p.X), points.Max(p => p.Y) - points.Min(p => p.Y));
        if (size < 20) return false;
        return (points[0] - points[^1]).Length <= Math.Max(20, size / 4);
    }

    // The backend's flag reasons, as people read them.
    private static string FlagReasonText(string? reason) => reason switch
    {
        null or "" => "None",
        "HighUncertainty" => "High uncertainty",
        "LowAgreement" => "Low agreement",
        "AgreementUnavailable" => "Agreement unavailable",
        "UncertaintyUnavailable" => "Uncertainty unavailable",
        "ScoreUnavailable" => "Score unavailable",
        "EmptyMask" => "Empty mask",
        "WeakStretch" => "Weak stretch (another frame between the same anchors is below the threshold)",
        _ => reason,
    };

    private static byte[] RenderMaskPng(InkCanvas ink, int frameWidth, int frameHeight)
    {
        if (ink.ActualWidth <= 24 || ink.ActualHeight <= 24)
            throw new InvalidOperationException("The annotation canvas is not ready yet.");

        var scale = Math.Min((ink.ActualWidth - 24) / frameWidth, (ink.ActualHeight - 24) / frameHeight);
        var offsetX = (ink.ActualWidth - frameWidth * scale) / 2;
        var offsetY = (ink.ActualHeight - frameHeight * scale) / 2;
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.Black, null, new Rect(0, 0, frameWidth, frameHeight));
            var transform = new Matrix(1 / scale, 0, 0, 1 / scale, -offsetX / scale, -offsetY / scale);
            // A closed outline marks the area inside it, so its inside is filled. Even-odd filling over all outlines
            // lets an outer and an inner outline make a ring (the myocardium). Open strokes stay as brush strokes.
            var outlines = new StreamGeometry { FillRule = FillRule.EvenOdd };
            using (var context = outlines.Open())
            {
                foreach (var stroke in ink.Strokes)
                {
                    var points = stroke.StylusPoints.Select(point => point.ToPoint()).ToList();
                    if (!IsClosedOutline(points)) continue;
                    context.BeginFigure(points[0], isFilled: true, isClosed: true);
                    context.PolyLineTo(points.Skip(1).ToList(), isStroked: false, isSmoothJoin: false);
                }
            }
            outlines.Transform = new MatrixTransform(transform);
            drawing.DrawGeometry(Brushes.White, null, outlines);
            foreach (var stroke in ink.Strokes)
            {
                var geometry = stroke.GetGeometry().Clone();
                geometry.Transform = new MatrixTransform(transform);
                drawing.DrawGeometry(Brushes.White, null, geometry);
            }
        }

        var bitmap = new RenderTargetBitmap(frameWidth, frameHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var bgra = new byte[frameWidth * frameHeight * 4];
        bitmap.CopyPixels(bgra, frameWidth * 4, 0);
        var binary = new byte[frameWidth * frameHeight];
        for (var pixel = 0; pixel < binary.Length; pixel++)
            binary[pixel] = bgra[pixel * 4 + 2] >= 128 ? (byte)255 : (byte)0;
        var mask = BitmapSource.Create(frameWidth, frameHeight, 96, 96, PixelFormats.Gray8, null, binary, frameWidth);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(mask));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static byte[] MergeBinaryMasks(byte[] existingPng, byte[] drawnPng, int width, int height, bool remove = false)
    {
        var existing = DecodeGray(existingPng, width, height);
        var drawn = DecodeGray(drawnPng, width, height);
        for (var pixel = 0; pixel < existing.Length; pixel++)
        {
            var wasSet = existing[pixel] >= 128;
            var painted = drawn[pixel] >= 128;
            existing[pixel] = (remove ? wasSet && !painted : wasSet || painted) ? (byte)255 : (byte)0;
        }

        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8, null, existing, width);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    private static byte[] DecodeGray(byte[] png, int width, int height)
    {
        using var input = new MemoryStream(png, writable: false);
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        if (frame.PixelWidth != width || frame.PixelHeight != height)
            throw new InvalidOperationException("The saved mask dimensions do not match this frame.");
        var gray = new FormatConvertedBitmap(frame, PixelFormats.Gray8, null, 0);
        var pixels = new byte[width * height];
        gray.CopyPixels(pixels, width, 0);
        return pixels;
    }

    private async void RunPropagation()
    {
        if (_currentLoop is null) return;
        try
        {
            var job = await _api.StartPropagationAsync(_currentLoop.Id);
            var wait = Page($"{_currentLoop.Name} - propagation", "The AI fills in the frames between your anchors. Each frame turns green as soon as it is done.");
            var frames = new FrameProgress(this, _currentLoop.FrameCount, _currentLoop.Anchors, null, onDark: false);
            wait.Children.Add(Card(frames.View));
            SetContent(Shell(_currentUser?.DisplayName ?? "Annotator", "Annotator", wait,
                ("My tasks", ShowAnnotatorTasks), ("Open annotation workspace", ShowWorkspace), ("Quality check & submit", ShowQualityCheck), ("Sign out", ShowSignIn)));
            frames.Update(job);

            while (job.Status is "Queued" or "Running")
            {
                await Task.Delay(600);
                job = await _api.GetPropagationJobAsync(job.Id);
                frames.Update(job);
            }

            if (job.Status != "Succeeded")
                throw new InvalidOperationException($"Propagation ended with status {job.Status}.");
            _propagationComplete = true;
            ShowQualityCheck();
        }
        catch (Exception error) when (error is ApiException or HttpRequestException or InvalidOperationException)
        {
            ShowApiError(error);
        }
    }

    private async void ShowQualityCheck()
    {
        if (_currentLoop is null || _currentTask is null)
        {
            MessageBox.Show("Choose a cine loop from My tasks first.", "EchoWave", MessageBoxButton.OK, MessageBoxImage.Information);
            ShowAnnotatorTasks();
            return;
        }

        ReviewCompleteness completeness;
        try
        {
            _currentLoop = await _api.GetLoopAsync(_currentLoop.Id);
            _currentFrames = await _api.GetFramesAsync(_currentLoop.Id);
            completeness = await _api.GetCompletenessAsync(_currentLoop.Id);
        }
        catch (Exception error) when (error is ApiException or HttpRequestException)
        {
            ShowApiError(error);
            return;
        }

        var threshold = _currentTask.EffectiveThreshold;
        var scored = _currentFrames.Where(frame => frame.Result?.Score is not null).ToList();
        var flaggedFrames = _currentFrames.Where(frame => frame.Result?.IsFlagged == true).ToList();
        var mean = scored.Count == 0 ? (double?)null : scored.Average(frame => frame.Result!.Score!.Value);
        var masks = _currentFrames.Count(frame => frame.Mask is not null);
        _propagationComplete = _currentFrames.Count == _currentLoop.FrameCount && masks == _currentLoop.FrameCount;

        _currentScreen = "QualityCheck";
        var p = Page($"{_currentLoop.Name} - quality check", _propagationComplete
            ? $"Propagation finished - {masks} of {_currentLoop.FrameCount} frames carry an annotation"
            : $"Working version - {masks} of {_currentLoop.FrameCount} frames currently carry an annotation");
        var cards = new UniformGrid { Columns = 4 };
        cards.Children.Add(Card(Stack(Txt(threshold.ToString("0.00"), 28), Txt("Threshold", 12, false, _muted), Txt(_currentTask.ThresholdOverride is null ? "dataset default" : "task override", 12, false, _muted))));
        cards.Children.Add(Card(Stack(Txt(flaggedFrames.Count.ToString(), 28, false, _orange), Txt("Flagged", 12, false, _orange), Txt("requires reviewer attention", 12, false, _muted))));
        cards.Children.Add(Card(Stack(Txt(scored.Count(frame => frame.Result?.IsFlagged == false).ToString(), 28), Txt("Not flagged", 12, false, _muted), Txt("among scored propagated frames", 12, false, _muted))));
        cards.Children.Add(Card(Stack(Txt(mean?.ToString("0.00") ?? "N/A", 28), Txt("Mean reliability", 12, false, _muted), Txt("available propagated scores only", 12, false, _muted))));
        p.Children.Add(cards);

        p.Children.Add(Txt("RELIABILITY ACROSS THE LOOP", 13, true, _muted));
        var bars = new UniformGrid { Columns = Math.Max(1, _currentFrames.Count), Height = 140, Margin = new Thickness(0, 10, 0, 20) };
        foreach (var frame in _currentFrames.OrderBy(frame => frame.Index))
        {
            var h = Math.Max(8, (frame.Result?.Score ?? 0) * 125);
            var color = frame.IsAnchor ? _dark : frame.Result?.IsFlagged == true ? _orange : new SolidColorBrush(Color.FromRgb(155, 157, 165));
            bars.Children.Add(new Border { Background = color, Height = h, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(2) });
        }
        p.Children.Add(Card(bars, 8));

        var contentGrid = new Grid();
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition());
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(330) });
        AddTo(contentGrid, Card(Stack(
            Txt("WHAT SUBMITTING DOES", 13, true),
            Txt($"1   All {_currentLoop.FrameCount} frames are submitted - not just the {flaggedFrames.Count} flagged frames - with their stored score and origin.", 12),
            Txt($"2   An immutable submitted version v{_currentLoop.LatestVersion + 1} is written.", 12),
            Txt("3   The loop becomes Under review. You lose write access until a reviewer returns it to you.", 12),
            Txt("4   Reliability is not Dice. It is a triage score used to decide which propagated frames need individual review.", 12)
        )), 0);

        var flagged = new StackPanel { Margin = new Thickness(14, 0, 0, 0) };
        flagged.Children.Add(Txt($"FLAGGED FRAMES - {flaggedFrames.Count}", 13, true, _muted));
        foreach (var frame in flaggedFrames)
        {
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            AddTo(row, Stack(Txt($"frame {frame.Index:00}", 13, true), Txt(frame.Result?.FlagReason is null ? "Flagged by backend" : FlagReasonText(frame.Result.FlagReason), 11, false, _muted)), 0);
            AddTo(row, Txt(frame.Result?.Score?.ToString("0.00") ?? "N/A", 12, true, _orange), 1);
            flagged.Children.Add(Card(row, 10));
        }
        AddTo(contentGrid, flagged, 1);
        p.Children.Add(contentGrid);

        var bottom = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        bottom.Children.Add(Btn("Save and close", ShowWorkspace));
        bottom.Children.Add(new Border { Width = 10 });
        var submit = Btn("Submit annotation set for review", SubmitCurrentLoop, true, 46);
        submit.IsEnabled = completeness.CanSubmit;
        foreach (var check in completeness.Checks.Where(check => check.Status == "Failed"))
            p.Children.Add(Txt(check.Message, 12, false, _orange));
        bottom.Children.Add(submit);
        p.Children.Add(bottom);

        SetContent(Shell(_currentUser?.DisplayName ?? "Annotator", "Annotator", p,
            ("My tasks", ShowAnnotatorTasks),
            ("Open annotation workspace", ShowWorkspace),
            ("Quality check & submit", ShowQualityCheck),
            ("Sign out", ShowSignIn)));
    }

    private async void SubmitCurrentLoop()
    {
        if (_currentLoop is null) return;
        try
        {
            var version = await _api.SubmitAsync(_currentLoop.Id);
            _submitted = true;
            MessageBox.Show($"Annotation set submitted as immutable v{version.Number}. It is now read-only until review.", "EchoWave", MessageBoxButton.OK, MessageBoxImage.Information);
            ShowAnnotatorTasks();
        }
        catch (Exception error) when (error is ApiException or HttpRequestException)
        {
            ShowApiError(error);
        }
    }

    // ---------- Reviewer screens ----------

    private async void ShowReviewerReviewsLive()
    {
        _currentScreen = "ReviewerReviews";
        try
        {
            var tasks = await _api.GetTasksAsync();
            var rows = new List<ReviewerLoopRow>();
            foreach (var task in tasks)
            {
                foreach (var loopId in task.LoopIds)
                {
                    var loop = await _api.GetLoopAsync(loopId);
                    var frames = await _api.GetFramesAsync(loopId);
                    var flagged = frames.Count(frame => frame.Result?.IsFlagged == true);
                    var progress = loop.Status == "UnderReview" ? "Open review" : "Browse only";
                    var reviewState = loop.Status switch
                    {
                        "ReturnedForCorrection" => "Returned",
                        "Approved" => "Approved",
                        _ => "Not submitted"
                    };
                    if (loop.Status == "UnderReview")
                    {
                        var queue = await _api.GetReviewQueueAsync(loopId);
                        progress = $"{queue.Reviewed} of {queue.ToReview} reviewed";
                        reviewState = queue.ActiveJob is not null ? "In review" :
                            queue.Pending.Count == 0 ? "Ready for approval" : queue.Reviewed == 0 ? "Awaiting review" : "In review";
                    }

                    rows.Add(new ReviewerLoopRow(loop.Id, task.Id, task.Name, loop.Name,
                        loop.LatestVersion > 0 ? $"v{loop.LatestVersion}" : "working",
                        flagged, progress, reviewState));
                }
            }

            var p = Page("My reviews", $"{tasks.Count} assigned tasks - {rows.Count} cine loops loaded from the backend");
            var grid = BasicGrid();
            grid.Columns.Add(new DataGridTextColumn { Header = "TASK", Binding = new System.Windows.Data.Binding("Task"), Width = 210 });
            grid.Columns.Add(new DataGridTextColumn { Header = "CASE", Binding = new System.Windows.Data.Binding("Case"), Width = 150 });
            grid.Columns.Add(new DataGridTextColumn { Header = "VERSION", Binding = new System.Windows.Data.Binding("Version"), Width = 90 });
            grid.Columns.Add(new DataGridTextColumn { Header = "FLAGGED", Binding = new System.Windows.Data.Binding("Flagged"), Width = 90 });
            grid.Columns.Add(new DataGridTextColumn { Header = "REVIEW PROGRESS", Binding = new System.Windows.Data.Binding("Progress"), Width = 180 });
            grid.Columns.Add(new DataGridTextColumn { Header = "STATUS", Binding = new System.Windows.Data.Binding("Status"), Width = 150 });
            var states = new[] { "All", "Awaiting review", "In review", "Ready for approval", "Returned", "Approved", "Not submitted" };
            var filters = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
            var chips = new List<Button>();
            var overview = Stack(Txt("REVIEW QUEUE", 11, true, _muted));
            void Filter(string state)
            {
                grid.ItemsSource = rows.Where(row => state == "All" || row.Status == state).ToList();
                foreach (var chip in chips)
                {
                    var selected = Equals(chip.Tag, state);
                    chip.Background = selected ? _blue : Brushes.White;
                    chip.Foreground = selected ? Brushes.White : _text;
                }
            }
            foreach (var state in states)
            {
                var count = state == "All" ? rows.Count : rows.Count(row => row.Status == state);
                var chip = Btn($"{state} {count}", () => Filter(state), height: 31);
                chip.Tag = state;
                chip.Margin = new Thickness(0, 0, 6, 5);
                chips.Add(chip);
                filters.Children.Add(chip);
                if (state != "All") overview.Children.Add(Txt($"{state} · {count}", 13));
            }
            p.Children.Add(filters);
            Filter("All");
            grid.MouseDoubleClick += (_, _) => OpenSelectedReviewerLoop(grid);
            grid.MinHeight = 320;
            var open = Btn("Open selected loop", () => OpenSelectedReviewerLoop(grid), true, 40);
            open.IsEnabled = false;
            open.Margin = new Thickness(0, 16, 0, 0);
            grid.SelectionChanged += (_, _) =>
            {
                var selected = grid.SelectedItem as ReviewerLoopRow;
                open.IsEnabled = selected is not null;
                open.Content = selected?.Status == "Ready for approval" ? "Check completeness" : "Open selected loop";
            };
            overview.Children.Add(open);
            p.Children.Add(WithInspector(grid, overview, 224));
            if (rows.Count == 0)
                p.Children.Add(Card(Txt("No loops are assigned to this reviewer.", 13, false, _muted)));

            SetContent(Shell(_currentUser?.DisplayName ?? "Expert Reviewer", "Expert Reviewer", p,
                ("My reviews", ShowReviewerReviews),
                ("Open frame browser", ShowReviewFlagged),
                ("Sign out", SignOut)));
        }
        catch (Exception error) when (error is ApiException or HttpRequestException)
        {
            ShowApiError(error);
        }
    }

    private async void OpenSelectedReviewerLoop(DataGrid grid)
    {
        if (grid.SelectedItem is not ReviewerLoopRow row)
        {
            MessageBox.Show("Select a loop first.", "EchoWave", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            _currentTask = (await _api.GetTasksAsync()).First(task => task.Id == row.TaskId);
            _currentLoop = await _api.GetLoopAsync(row.LoopId);
            _reviewFrameFilter = _currentLoop.Status == "UnderReview" ? "Flagged" : "All";
            _currentFlaggedFrame = 0;
            if (row.Status == "Ready for approval" && _currentLoop.Status == "UnderReview") ShowLiveApproval();
            else ShowReviewerFrameBrowser();
        }
        catch (Exception error) when (error is ApiException or HttpRequestException or InvalidOperationException)
        {
            ShowApiError(error);
        }
    }

    private async void ShowReviewerFrameBrowser()
    {
        if (_currentLoop is null || _currentTask is null)
        {
            MessageBox.Show("Choose a loop from My reviews first.", "EchoWave", MessageBoxButton.OK, MessageBoxImage.Information);
            ShowReviewerReviewsLive();
            return;
        }

        try
        {
            _currentLoop = await _api.GetLoopAsync(_currentLoop.Id);
            if (_currentLoop.Status == "UnderReview")
            {
                _reviewQueue = await _api.GetReviewQueueAsync(_currentLoop.Id);
            }
            else
            {
                var frames = await _api.GetFramesAsync(_currentLoop.Id);
                var browseFrames = frames.Select(frame => new ReviewFrameView(
                    frame.Index, frame.IsAnchor, frame.IsAnchor, frame.Mask?.Origin ?? "None", "Working",
                    frame.Mask?.RevisionNo ?? 0, frame.Result?.Uncertainty, frame.Result?.Agreement,
                    frame.Result?.Score, frame.Result?.IsFlagged ?? false, frame.Result?.FlagReason,
                    null, null, null)).ToList();
                _reviewQueue = new ReviewQueueView(_currentLoop.Id, _currentLoop.LatestVersion, 0, 0, [], browseFrames, null);
            }

            var flagged = _reviewQueue.Frames.Where(frame => frame.IsFlagged).ToList();
            var normal = _reviewQueue.Frames.Where(frame => !frame.IsFlagged).ToList();
            var pendingIds = _reviewQueue.Pending.Select(frame => frame.Index).ToHashSet();
            var reviewOrder = _reviewQueue.Pending.Concat(flagged.Where(frame => !pendingIds.Contains(frame.Index))).ToList();
            var visible = _reviewFrameFilter switch
            {
                "Flagged" => reviewOrder,
                "Normal" => normal,
                _ => _reviewQueue.Frames.ToList()
            };
            if (visible.Count == 0)
            {
                _reviewFrameFilter = "All";
                visible = _reviewQueue.Frames.ToList();
            }
            if (visible.Count == 0)
                throw new InvalidOperationException("This loop contains no frames to display.");
            if (visible.All(frame => frame.Index != _currentFlaggedFrame))
                _currentFlaggedFrame = visible[0].Index;

            var selected = _reviewQueue.Frames.First(frame => frame.Index == _currentFlaggedFrame);
            var imagePng = await _api.GetFrameImageAsync(_currentLoop.Id, selected.Index);
            _reviewLoadedMaskPng = await _api.TryGetFrameMaskAsync(_currentLoop.Id, selected.Index);
            RenderReviewerBrowser(imagePng, selected, visible, flagged.Count, normal.Count);
        }
        catch (Exception error) when (error is ApiException or HttpRequestException or InvalidOperationException)
        {
            ShowApiError(error);
        }
    }

    private void RenderReviewerBrowser(byte[] imagePng, ReviewFrameView selected, IReadOnlyList<ReviewFrameView> visible, int flaggedCount, int normalCount)
    {
        if (_currentLoop is null || _currentTask is null || _reviewQueue is null) return;
        var activeJob = _liveRepropagation?.LoopId == _currentLoop.Id ? _liveRepropagation : _reviewQueue.ActiveJob;
        _currentScreen = activeJob is null ? "ReviewFlagged" : "Repropagation";
        var root = new Grid { Background = Brushes.White };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(52) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(64) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        AddTo(root, Header(_currentUser?.DisplayName ?? "Expert Reviewer", "Expert Reviewer"), 0, 0);

        var info = new Grid { Margin = new Thickness(18, 8, 18, 8) };
        info.ColumnDefinitions.Add(new ColumnDefinition());
        info.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        AddTo(info, Stack(Txt($"{_currentLoop.Name} - version {_reviewQueue.Version}", 16, true),
            Txt($"{_currentTask.Name} - {_currentLoop.FrameCount} frames - threshold {_currentTask.EffectiveThreshold:0.00} - {_currentLoop.Status}", 12, false, _muted)), 0);
        var reviewActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var progress = Txt($"Flagged decisions   {_reviewQueue.Reviewed} / {_reviewQueue.ToReview}", 13, true);
        progress.VerticalAlignment = VerticalAlignment.Center;
        progress.Margin = new Thickness(0, 0, 14, 0);
        reviewActions.Children.Add(progress);
        var backToReviews = Btn("Back to My reviews", ShowReviewerReviews, false, 36);
        backToReviews.Margin = new Thickness(0, 0, 8, 0);
        reviewActions.Children.Add(backToReviews);
        var signOut = Btn("Sign out", SignOut, false, 36);
        signOut.Foreground = _red;
        reviewActions.Children.Add(signOut);
        AddTo(info, reviewActions, 1);
        AddTo(root, new Border { Child = info, BorderBrush = _border, BorderThickness = new Thickness(0, 0, 0, 1) }, 0, 1);

        var main = new Grid();
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(310) });
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(330) });

        var list = new StackPanel();
        list.Children.Add(Txt("FRAME BROWSER", 12, true, _muted));
        var toggle = new UniformGrid { Columns = 3, Margin = new Thickness(0, 8, 0, 10) };
        foreach (var filter in new[] { (Name: "Flagged", Count: flaggedCount), (Name: "Normal", Count: normalCount), (Name: "All", Count: _reviewQueue.Frames.Count) })
        {
            var filterName = filter.Name;
            toggle.Children.Add(Btn($"{filterName} {filter.Count}", () =>
            {
                _reviewFrameFilter = filterName;
                ShowReviewerFrameBrowser();
            }, _reviewFrameFilter == filterName, 36));
        }
        list.Children.Add(toggle);
        foreach (var frame in visible)
        {
            var status = frame.Decision ?? (frame.IsAnchor ? "Anchor" : frame.IsFlagged ? "Awaiting review" : "Normal - browse only");
            var score = frame.Score is { } value ? value.ToString("0.00") : "--";
            var frameIndex = frame.Index;
            var button = Btn($"frame {frameIndex:00}     {score}\n{status}", () =>
            {
                _currentFlaggedFrame = frameIndex;
                ShowReviewerFrameBrowser();
            }, frameIndex == selected.Index, 62);
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            button.Margin = new Thickness(0, 2, 0, 2);
            list.Children.Add(button);
        }
        AddTo(main, new Border { Child = new ScrollViewer { Content = list }, BorderBrush = _border, BorderThickness = new Thickness(0, 0, 1, 0), Padding = new Thickness(18) }, 0);

        var canvas = new Grid { Background = _dark, ClipToBounds = true };
        canvas.Children.Add(new Image { Source = ImageFromPng(imagePng), Stretch = Stretch.Uniform, Margin = new Thickness(12), IsHitTestVisible = false });
        if (_reviewLoadedMaskPng is not null)
            canvas.Children.Add(new Image { Source = MaskOverlayFromPng(_reviewLoadedMaskPng), Stretch = Stretch.Uniform, Margin = new Thickness(12), IsHitTestVisible = false });
        var canCorrect = _currentLoop.Status == "UnderReview" && !selected.IsAnchor && activeJob is null;
        _reviewInk = new InkCanvas
        {
            Background = Brushes.Transparent,
            EditingMode = canCorrect ? InkCanvasEditingMode.Ink : InkCanvasEditingMode.None,
            DefaultDrawingAttributes = new DrawingAttributes { Color = Color.FromRgb(117, 226, 193), Width = 4, Height = 4, IgnorePressure = true }
        };
        canvas.Children.Add(_reviewInk);
        var title = Txt($"frame {selected.Index:00} - {(selected.IsFlagged ? "flagged" : "normal")}", 12, true, Brushes.White);
        title.Margin = new Thickness(18);
        title.IsHitTestVisible = false;
        canvas.Children.Add(title);
        if (activeJob is not null)
        {
            _liveRepropagationStatus = Txt("", 12, color: Brushes.White);
            _liveRepropagationProgress = new ProgressBar { Height = 6, Margin = new Thickness(0, 12, 0, 9), Foreground = _green };
            var range = activeJob.Intervals.FirstOrDefault();
            int[] rangeTrusted = range is null ? [] : new[] { range.TrustedStart ? range.Start : -1, range.TrustedEnd ? range.End : -1 }.Where(f => f >= 0).ToArray();
            _liveRepropagationFrames = new FrameProgress(this, _currentLoop.FrameCount, rangeTrusted,
                range is null ? null : (range.Start, range.End), onDark: true);
            var panel = Stack(
                Txt("Re-propagating interval", 16, true, Brushes.White), _liveRepropagationProgress, _liveRepropagationStatus, _liveRepropagationFrames.View,
                Txt("Trusted masks remain in place. Regenerated masks are scored before the queue refreshes.", 12, color: ColorBrush("#CBD5E1")));
            canvas.Children.Add(new Border
            {
                Child = panel, Background = ColorBrush("#282B34"), BorderBrush = ColorBrush("#515865"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(18),
                MaxWidth = 365, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            });
            UpdateRepropagationProgress(activeJob);
        }
        AddTo(main, canvas, 1);

        var details = new StackPanel { Margin = new Thickness(20) };
        details.Children.Add(Txt(selected.IsFlagged ? "QUALITY SIGNALS" : "NORMAL FRAME", 12, true, _muted));
        details.Children.Add(Txt($"Reliability score                 {FormatReviewMetric(selected.Score)}", 14, false, selected.IsFlagged ? _orange : _green));
        details.Children.Add(Txt($"Model uncertainty              {FormatReviewMetric(selected.Uncertainty)}", 14));
        details.Children.Add(Txt($"Agreement (A)                      {FormatReviewMetric(selected.Agreement)}", 14));
        var agreementNote = Txt("Between two anchors: overlap of the forward and backward tracks. Before the first or after the last anchor: overlap of the track and the U-Net.", 11, false, _muted);
        agreementNote.TextWrapping = TextWrapping.Wrap;
        details.Children.Add(agreementNote);
        var reasonText = Txt($"Flag reason: {FlagReasonText(selected.FlagReason)}", 13);
        reasonText.TextWrapping = TextWrapping.Wrap;
        details.Children.Add(reasonText);
        details.Children.Add(new Border { Height = 18, Background = Brushes.Transparent });
        details.Children.Add(Txt("ANNOTATION", 12, true, _muted));
        details.Children.Add(Txt($"Origin                                  {selected.Origin}", 13));
        details.Children.Add(Txt($"Revision                               {selected.RevisionNo}", 13));
        details.Children.Add(Txt($"Decision                               {selected.Decision ?? "None"}", 13));
        if (!selected.IsFlagged)
            details.Children.Add(Card(Txt("This frame passed the threshold. It can now be browsed, and the expert may still draw and save a correction if an error is visible.", 12, false, _muted), 12));

        var position = visible.ToList().FindIndex(frame => frame.Index == selected.Index);
        var navigation = new UniformGrid { Columns = 2, Margin = new Thickness(0, 12, 0, 18) };
        var previous = Btn("Previous frame", () => { _currentFlaggedFrame = visible[Math.Max(0, position - 1)].Index; ShowReviewerFrameBrowser(); }, false, 38);
        previous.IsEnabled = position > 0;
        var next = Btn("Next frame", () => { _currentFlaggedFrame = visible[Math.Min(visible.Count - 1, position + 1)].Index; ShowReviewerFrameBrowser(); }, false, 38);
        next.IsEnabled = position >= 0 && position < visible.Count - 1;
        navigation.Children.Add(previous);
        navigation.Children.Add(next);
        details.Children.Add(navigation);

        var save = Btn("Save expert correction", SaveReviewerCorrectionLive, true, 44);
        save.IsEnabled = canCorrect;
        var accept = Btn("Accept propagated frame", AcceptCurrentFlagLive, false, 40);
        accept.IsEnabled = canCorrect && _reviewQueue.Pending.Any(frame => frame.Index == selected.Index);
        var reject = Btn("Reject and re-propagate", RejectCurrentFlagLive, false, 40);
        reject.IsEnabled = canCorrect && !selected.IsTrusted;
        reject.Foreground = _orange;
        details.Children.Add(save);
        if (canCorrect && _reviewLoadedMaskPng is not null)
            details.Children.Add(Btn("Remove painted area from mask", () => SaveReviewerCorrectionLive(remove: true), false, 40));
        details.Children.Add(new Border { Height = 8, Background = Brushes.Transparent });
        details.Children.Add(accept);
        details.Children.Add(new Border { Height = 8, Background = Brushes.Transparent });
        details.Children.Add(reject);
        if (_currentLoop.Status == "UnderReview")
        {
            var approve = Btn("Completeness and approval", ShowLiveApproval, false, 42);
            approve.IsEnabled = activeJob is null;
            details.Children.Add(approve);
        }
        if (activeJob is not null)
        {
            var cancel = Btn("Cancel run", height: 38);
            cancel.IsEnabled = !activeJob.CancelRequested;
            cancel.Click += async (_, _) =>
            {
                cancel.IsEnabled = false;
                try { UpdateRepropagationProgress(await _api.CancelPropagationJobAsync(activeJob.Id)); }
                catch (Exception error) when (error is ApiException or HttpRequestException)
                {
                    cancel.IsEnabled = true;
                    ShowApiError(error);
                }
            };
            details.Children.Add(cancel);
        }
        AddTo(main, new Border { Child = new ScrollViewer { Content = details }, BorderBrush = _border, BorderThickness = new Thickness(1, 0, 0, 0) }, 2);

        AddTo(root, main, 0, 2);
        SetContent(root);
    }

    private static string FormatReviewMetric(double? value) => value is null ? "Not available" : value.Value.ToString("0.00");

    private void SaveReviewerCorrectionLive() => SaveReviewerCorrectionLive(remove: false);

    private async void SaveReviewerCorrectionLive(bool remove)
    {
        if (_currentLoop is null || _reviewInk is null) return;
        if (_reviewInk.Strokes.Count == 0)
        {
            MessageBox.Show("Draw the correction on the image first.", "EchoWave", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            var drawn = RenderMaskPng(_reviewInk, _currentLoop.Width, _currentLoop.Height);
            var png = _reviewLoadedMaskPng is null ? drawn : MergeBinaryMasks(_reviewLoadedMaskPng, drawn, _currentLoop.Width, _currentLoop.Height, remove);
            var decision = await _api.CorrectFrameAsync(_currentLoop.Id, _currentFlaggedFrame, png);
            MessageBox.Show($"Frame {decision.FrameIndex:00} was saved as an expert correction.", "EchoWave", MessageBoxButton.OK, MessageBoxImage.Information);
            await MoveToNextUnreviewedFlagLive();
        }
        catch (Exception error) when (error is ApiException or HttpRequestException or InvalidOperationException)
        {
            ShowApiError(error);
        }
    }

    private async void AcceptCurrentFlagLive()
    {
        if (_currentLoop is null) return;
        try
        {
            await _api.AcceptFrameAsync(_currentLoop.Id, _currentFlaggedFrame);
            await MoveToNextUnreviewedFlagLive();
        }
        catch (Exception error) when (error is ApiException or HttpRequestException)
        {
            ShowApiError(error);
        }
    }

    private async void RejectCurrentFlagLive()
    {
        if (_currentLoop is not { } loop || _liveRepropagation is not null) return;
        try
        {
            var job = await _api.RejectFrameAsync(loop.Id, _currentFlaggedFrame);
            _liveRepropagation = job;
            ShowReviewerFrameBrowser();
            while (job.Status is "Queued" or "Running")
            {
                await Task.Delay(600);
                job = await _api.GetPropagationJobAsync(job.Id);
                _liveRepropagation = job;
                if (_currentLoop?.Id == loop.Id) UpdateRepropagationProgress(job);
            }
            if (job.Status is not ("Succeeded" or "Canceled" or "Cancelled"))
                throw new InvalidOperationException($"Re-propagation ended with status {job.Status}.");
        }
        catch (Exception error) when (error is ApiException or HttpRequestException or InvalidOperationException)
        {
            ShowApiError(error);
        }
        finally
        {
            _liveRepropagation = null;
            if (_currentLoop?.Id == loop.Id && _currentScreen is "ReviewFlagged" or "Repropagation")
                ShowReviewerFrameBrowser();
        }
    }

    private void UpdateRepropagationProgress(JobView job)
    {
        if (_liveRepropagationStatus is null || _liveRepropagationProgress is null) return;
        var interval = job.Intervals.FirstOrDefault();
        var range = interval is null ? "" : $"Frames {interval.Start:00}–{interval.End:00} · ";
        _liveRepropagationStatus.Text = $"{range}{(job.CancelRequested ? "Cancel requested" : job.Status)} · {job.IntervalsDone}/{job.IntervalsTotal} intervals";
        _liveRepropagationProgress.Maximum = Math.Max(1, job.FramesTotal);
        _liveRepropagationProgress.Value = job.FramesDone;
        _liveRepropagationProgress.IsIndeterminate = job.Status == "Running" && job.FramesDone == 0;
        _liveRepropagationFrames?.Update(job);
    }

    private async Task MoveToNextUnreviewedFlagLive()
    {
        if (_currentLoop is null) return;
        _reviewQueue = await _api.GetReviewQueueAsync(_currentLoop.Id);
        if (_reviewQueue.Pending.Count > 0)
        {
            _currentFlaggedFrame = _reviewQueue.Pending[0].Index;
            _reviewFrameFilter = "Flagged";
        }
        else
        {
            MessageBox.Show("All flagged frames have reviewer decisions. Normal and All browsing are still available.", "EchoWave", MessageBoxButton.OK, MessageBoxImage.Information);
            _reviewFrameFilter = "All";
        }
        ShowReviewerFrameBrowser();
    }

    private async void ShowLiveApproval()
    {
        if (_currentLoop is not { } loop) return;
        try
        {
            var result = await _api.GetCompletenessAsync(loop.Id);
            var versions = await _api.GetVersionsAsync(loop.Id);
            _currentScreen = "Approval";
            var page = Page("Completeness and approval", $"{_currentTask?.Name}  ›  {loop.Name}");
            var checks = Stack(Txt("COMPLETENESS CHECKS", 11, true, _muted));
            foreach (var check in result.Checks)
                checks.Children.Add(Card(Txt($"{check.Status} · {check.Message}", color: check.Status == "Passed" ? _green : _text), 10));
            var versionsPanel = Stack(Txt("VERSION HISTORY", 11, true, _muted));
            foreach (var version in versions.OrderBy(item => item.Number))
                versionsPanel.Children.Add(Card(Stack(Txt($"v{version.Number} · {version.Kind}", 14, true),
                    Txt($"{version.FrameCount} frames · {version.CreatedBy.DisplayName}", 12, color: _muted)), 10));
            versionsPanel.Children.Add(Txt("Approval locks this cine loop. Task and dataset completion follow their approved loops.", 12, color: _muted));
            page.Children.Add(WithInspector(checks, versionsPanel, 290));

            var approve = Btn("Approve and lock", async () =>
            {
                try
                {
                    var version = await _api.ApproveAsync(loop.Id);
                    MessageBox.Show($"Approved version {version.Number}. A manager can now export it.", "EchoWave");
                    ShowLiveApproval();
                }
                catch (Exception error) when (error is ApiException or HttpRequestException) { ShowApiError(error); }
            }, true);
            approve.IsEnabled = result.CanApprove;
            var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            var export = Btn("Export set");
            export.IsEnabled = false;
            export.Margin = new Thickness(0, 0, 8, 0);
            actions.Children.Add(export);
            if (result.Status == "UnderReview")
            {
                page.Children.Add(Txt("Reason for returning to annotator"));
                var reason = new TextBox { MaxLength = 1000, MinHeight = 46, TextWrapping = TextWrapping.Wrap };
                page.Children.Add(reason);
                var sendBack = Btn("Return for correction", async () =>
                {
                    try
                    {
                        await _api.ReturnAsync(loop.Id, reason.Text.Trim());
                        ShowReviewerReviewsLive();
                    }
                    catch (Exception error) when (error is ApiException or HttpRequestException) { ShowApiError(error); }
                });
                sendBack.IsEnabled = false;
                reason.TextChanged += (_, _) => sendBack.IsEnabled = reason.Text.Trim().Length >= 10;
                sendBack.Margin = new Thickness(0, 0, 8, 0);
                actions.Children.Add(sendBack);
            }
            actions.Children.Add(approve);
            page.Children.Add(actions);
            page.Children.Add(Txt(result.Status == "Approved" ? "A manager can export this approved set." :
                "A manager can export this set after approval.", 12, color: _muted));
            SetContent(Shell(_currentUser?.DisplayName ?? "Expert Reviewer", "Expert Reviewer", page,
                ("My reviews", ShowReviewerReviewsLive), ("Back to frames", ShowReviewerFrameBrowser), ("Sign out", SignOut)));
        }
        catch (Exception error) when (error is ApiException or HttpRequestException) { ShowApiError(error); }
    }

    private void ShowReviewerReviews() => ShowReviewerReviewsLive();

    private void ShowReviewerReviewsLegacy()
    {
        _currentScreen = "ReviewerReviews";
        var p = Page("My reviews", "2 tasks · 6 submitted cine loops");
        var filters = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 16) };
        foreach (var x in new[] { "All 6", "Awaiting review 2", "In review 1", "Ready for approval 1", "Returned 1", "Approved 1" })
        {
            var b = Btn(x, () => MessageBox.Show($"Filter '{x}' selected. Demo data is displayed for the prototype."), x == "All 6", 34);
            b.Margin = new Thickness(0, 0, 8, 0);
            filters.Children.Add(b);
        }
        p.Children.Add(filters);

        var grid = BasicGrid();
        grid.Columns.Add(new DataGridTextColumn { Header = "CASE", Binding = new System.Windows.Data.Binding("Case"), Width = 1.4 * 130 });
        grid.Columns.Add(new DataGridTextColumn { Header = "SUBMITTED", Binding = new System.Windows.Data.Binding("Submitted"), Width = 1.2 * 130 });
        grid.Columns.Add(new DataGridTextColumn { Header = "VERSION", Binding = new System.Windows.Data.Binding("Version"), Width = .8 * 100 });
        grid.Columns.Add(new DataGridTextColumn { Header = "FLAGGED", Binding = new System.Windows.Data.Binding("Flagged"), Width = .8 * 100 });
        grid.Columns.Add(new DataGridTextColumn { Header = "REVIEW PROGRESS", Binding = new System.Windows.Data.Binding("Progress"), Width = 1.8 * 150 });
        grid.Columns.Add(new DataGridTextColumn { Header = "STATUS", Binding = new System.Windows.Data.Binding("Status"), Width = 1.6 * 140 });
        grid.ItemsSource = new[]
        {
            new { Case="loop_002", Submitted="18 Oct, 14:20", Version="v1", Flagged="5", Progress="returned", Status="Returned for correction" },
            new { Case="loop_009", Submitted="19 Oct, 10:05", Version="v2", Flagged="1", Progress="1 of 1 reviewed", Status="Approved" },
            new { Case="loop_001", Submitted="19 Oct, 16:48", Version="v1", Flagged="2", Progress="2 of 2 reviewed", Status="Ready for approval" },
            new { Case="loop_007", Submitted="20 Oct, 17:02", Version="v1", Flagged="0", Progress="nothing to inspect", Status="Awaiting review" },
            new { Case="loop_003", Submitted="21 Oct, 09:40", Version="v1", Flagged="3", Progress="0 of 3 reviewed", Status="Awaiting review" },
            new { Case="loop_004", Submitted="21 Oct, 11:12", Version="v1", Flagged="4", Progress=$"{Math.Min(_reviewedFlaggedFrames.Count, 4)} of 4 reviewed", Status=_approved ? "Approved" : _submitted ? "In review · you" : "Awaiting review" }
        };
        grid.MouseDoubleClick += (_, _) => ShowReviewFlagged();
        p.Children.Add(grid);
        p.Children.Add(new Border { Height = 20, Background = Brushes.Transparent });
        p.Children.Add(Btn("Continue loop_004", ShowReviewFlagged, true, 44));

        SetContent(Shell("N. More", "Expert Reviewer", p,
            ("My reviews", ShowReviewerReviews),
            ("Review flagged frame", ShowReviewFlagged),
            ("Re-propagation in progress", ShowRepropagation),
            ("Completeness & approval", ShowApproval),
            ("Sign out", ShowSignIn)));
    }

    private void ShowReviewFlagged() => ShowReviewerFrameBrowser();

    private void ShowReviewFlaggedLegacy()
    {
        _currentScreen = "ReviewFlagged";
        var root = new Grid { Background = Brushes.White };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(52) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(60) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        AddTo(root, Header("N. More", "Expert Reviewer"), 0, 0);
        var info = new Grid { Margin = new Thickness(18, 8, 18, 8) };
        info.ColumnDefinitions.Add(new ColumnDefinition());
        info.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        AddTo(info, Stack(
            Txt("loop_004 · submitted v1 by L. Fatima", 16, true),
            Txt("task_01 · 24 frames · threshold 0.80 · under review", 12, false, _muted)
        ), 0);
        AddTo(info, Txt($"Flagged frames reviewed   {_reviewedFlaggedFrames.Count} / 4", 13, true), 1);
        AddTo(root, new Border { Child = info, BorderBrush = _border, BorderThickness = new Thickness(0, 0, 0, 1) }, 0, 1);

        var main = new Grid();
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(310) });
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(320) });

        var list = new StackPanel();
        list.Children.Add(Txt("SHOWING", 12, true, _muted));
        var toggle = new UniformGrid { Columns = 2, Margin = new Thickness(0, 8, 0, 10) };
        toggle.Children.Add(Btn("Flagged 4", null, true, 36));
        toggle.Children.Add(Btn("All 24", () => MessageBox.Show("All-frame browsing is available in the full backend-connected version."), false, 36));
        list.Children.Add(toggle);
        foreach (var f in DemoData.FlaggedFrames)
        {
            var selected = f.Frame == _currentFlaggedFrame;
            var b = Btn($"frame {f.Frame:00}     {f.Reliability:0.00}\n{_flagStatus[f.Frame]}", () =>
            {
                _currentFlaggedFrame = f.Frame;
                ShowReviewFlagged();
            }, selected, 62);
            b.HorizontalContentAlignment = HorizontalAlignment.Left;
            b.Margin = new Thickness(0, 2, 0, 2);
            list.Children.Add(b);
        }
        list.Children.Add(new Border { Height = 16, Background = Brushes.Transparent });
        list.Children.Add(Txt("The other 20 frames were accepted as propagated and are not queued.", 11, false, _muted));
        AddTo(main, new Border { Child = new ScrollViewer { Content = list }, BorderBrush = _border, BorderThickness = new Thickness(0, 0, 1, 0), Padding = new Thickness(20) }, 0);

        var canvas = new Grid { Background = _dark };
        canvas.Children.Add(new Image { Source = CreateDemoUltrasound(), Stretch = Stretch.Uniform, Margin = new Thickness(50) });
        var correctionInk = new InkCanvas
        {
            Background = Brushes.Transparent,
            EditingMode = InkCanvasEditingMode.Ink,
            DefaultDrawingAttributes = new DrawingAttributes { Color = Color.FromRgb(117, 226, 193), Width = 3, Height = 3, IgnorePressure = true }
        };
        _reviewInk = correctionInk;
        canvas.Children.Add(correctionInk);
        var frameTitle = Txt($"frame {_currentFlaggedFrame:00} · correcting", 12, true, Brushes.White);
        frameTitle.Margin = new Thickness(18);
        canvas.Children.Add(frameTitle);
        AddTo(main, canvas, 1);

        var fdata = DemoData.FlaggedFrames.First(f => f.Frame == _currentFlaggedFrame);
        var details = new StackPanel { Margin = new Thickness(20) };
        details.Children.Add(Txt("WHY IT WAS FLAGGED", 12, true, _muted));
        details.Children.Add(Txt($"Reliability                         {fdata.Reliability:0.00}", 14, false, _orange));
        details.Children.Add(Txt($"Model uncertainty              {(1 - fdata.Reliability) / 2:0.00}", 14));
        details.Children.Add(Txt($"Forward–backward agreement   {Math.Max(0.50, fdata.Reliability - .04):0.00}", 14));
        details.Children.Add(new Border { Height = 20, Background = Brushes.Transparent });
        details.Children.Add(Txt("WHERE IT CAME FROM", 12, true, _muted));
        details.Children.Add(Txt("Origin                                      Propagated", 13));
        details.Children.Add(Txt("Between anchors                        07 → 15", 13));
        details.Children.Add(Txt("Prior review                                None", 13));
        details.Children.Add(new Border { Height = 28, Background = Brushes.Transparent });

        var save = Btn("Save correction and continue", SaveReviewerCorrection, true, 46);
        var accept = Btn("Accept as propagated", AcceptCurrentFlag, false, 42);
        var reject = Btn("Reject and re-propagate 07–15", ShowRepropagation, false, 42);
        reject.Foreground = _orange;
        var ret = Btn("Return whole set to annotator", ReturnWholeSet, false, 42);
        ret.Foreground = _orange;
        details.Children.Add(save);
        details.Children.Add(new Border { Height = 8, Background = Brushes.Transparent });
        details.Children.Add(accept);
        details.Children.Add(new Border { Height = 8, Background = Brushes.Transparent });
        details.Children.Add(reject);
        details.Children.Add(new Border { Height = 20, Background = Brushes.Transparent });
        details.Children.Add(ret);
        AddTo(main, new Border { Child = new ScrollViewer { Content = details }, BorderBrush = _border, BorderThickness = new Thickness(1, 0, 0, 0) }, 2);

        AddTo(root, main, 0, 2);
        SetContent(root);
    }

    private void SaveReviewerCorrection() => SaveReviewerCorrectionLive();

    private void SaveReviewerCorrectionLegacy()
    {
        _reviewedFlaggedFrames.Add(_currentFlaggedFrame);
        _flagStatus[_currentFlaggedFrame] = "Corrected by you · verified";
        if (_reviewInk != null) _reviewInk.Strokes.Clear();
        MoveToNextUnreviewedFlag();
    }

    private void AcceptCurrentFlag() => AcceptCurrentFlagLive();

    private void AcceptCurrentFlagLegacy()
    {
        _reviewedFlaggedFrames.Add(_currentFlaggedFrame);
        _flagStatus[_currentFlaggedFrame] = "Accepted as propagated";
        MoveToNextUnreviewedFlag();
    }

    private void MoveToNextUnreviewedFlag()
    {
        var next = DemoData.FlaggedFrames.Select(x => x.Frame).FirstOrDefault(f => !_reviewedFlaggedFrames.Contains(f), -1);
        if (next == -1)
        {
            MessageBox.Show("All 4 flagged frames now have a reviewer decision. You can continue to completeness & approval.", "EchoWave", MessageBoxButton.OK, MessageBoxImage.Information);
            ShowApproval();
            return;
        }
        _currentFlaggedFrame = next;
        ShowReviewFlagged();
    }

    private void ReturnWholeSet()
    {
        _submitted = false;
        _approved = false;
        _repropagationRunning = false;
        _reviewedFlaggedFrames.Clear();
        MessageBox.Show("The whole set was returned to the annotator. Editing is unlocked and a new submission will create the next version.", "EchoWave", MessageBoxButton.OK, MessageBoxImage.Information);
        ShowAnnotatorTasks();
    }

    private void ShowRepropagation()
    {
        _currentScreen = "Repropagation";
        _repropagationRunning = true;
        var root = new Grid { Background = Brushes.White };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(52) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(50) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        AddTo(root, Header("N. More", "Expert Reviewer"), 0, 0);
        AddTo(root, Stack(
            Txt("loop_004 · same review screen, run in progress", 15, true),
            Txt("task_01 · re-propagating interval 07–15", 12, false, _muted)
        ).ToBorder(_border), 0, 1);

        var main = new Grid();
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(270) });
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(320) });

        var frames = new StackPanel { Margin = new Thickness(18) };
        frames.Children.Add(Txt("FRAMES IN 07–15", 12, true, _muted));
        foreach (var i in Enumerable.Range(7, 9))
        {
            frames.Children.Add(new Border
            {
                Child = Stack(Txt($"frame {i:00}", 13, true), Txt(i == 10 ? "Regenerating now" : i == 11 ? "Your correction · kept as anchor" : i == 7 || i == 15 ? "Anchor · drawn by annotator" : "Regenerated", 11, false, i == 10 ? _blue : _muted)),
                Padding = new Thickness(10),
                BorderBrush = _border,
                BorderThickness = new Thickness(0, 0, 0, 1)
            });
        }
        AddTo(main, frames, 0);

        var center = new Grid { Background = _dark };
        var modal = new Border
        {
            Width = 520,
            Height = 280,
            Background = ColorBrush("#24252A"),
            BorderBrush = ColorBrush("#3C3D44"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(26)
        };
        var progress = new ProgressBar { Minimum = 0, Maximum = 7, Value = 4, Height = 10 };
        var finish = Btn("Complete re-propagation (demo)", CompleteRepropagation, true, 42);
        modal.Child = Stack(
            Txt("Re-propagating frames 08–14", 17, true, Brushes.White),
            Txt("MedSAM2 · university server · anchors 07, 11 and 15", 12, false, Brushes.LightGray),
            progress,
            Txt("4 of 7 frames regenerated · demo run", 11, false, Brushes.LightGray),
            Txt("● Read anchors 07, 11 and 15                         done", 12, false, ColorBrush("#75E2C1")),
            Txt("● Forward pass 07 → 15                             done", 12, false, ColorBrush("#75E2C1")),
            Txt("● Backward pass 15 → 07                             running", 12, false, ColorBrush("#E7A33C")),
            Txt("○ Score uncertainty and agreement                   waiting", 12, false, Brushes.LightGray),
            new Border { Height = 10, Background = Brushes.Transparent },
            finish
        );
        center.Children.Add(modal);
        AddTo(main, center, 1);

        var right = new StackPanel { Margin = new Thickness(20) };
        right.Children.Add(Txt("WHAT THIS RUN CHANGES", 12, true, _muted));
        right.Children.Add(Txt("✓ Your correction to frame 11 is kept and used as an extra anchor for this interval.", 12, false, _green));
        right.Children.Add(Txt("✕ Frames 08–10 and 12–14 are discarded and regenerated.", 12, false, _orange));
        right.Children.Add(Txt("→ New frames are scored again against 0.80.", 12));
        right.Children.Add(Txt("🔒 v1 is untouched. The run is recorded in version history.", 12));
        right.Children.Add(new Border { Height = 24, Background = Brushes.Transparent });
        right.Children.Add(Btn("Cancel run", () => { _repropagationRunning = false; ShowReviewFlagged(); }, false, 42));
        AddTo(main, right, 2);

        AddTo(root, main, 0, 2);
        SetContent(root);
    }

    private void CompleteRepropagation()
    {
        _repropagationRunning = false;
        _flagStatus[12] = "Awaiting review · regenerated";
        _reviewedFlaggedFrames.Remove(12);
        MessageBox.Show("Re-propagation completed. The regenerated interval has been rescored and frame 12 is back in the review queue.", "EchoWave", MessageBoxButton.OK, MessageBoxImage.Information);
        ShowReviewFlagged();
    }

    private void ShowApproval()
    {
        _currentScreen = "Approval";
        var allReviewed = _reviewedFlaggedFrames.Count >= 4 && !_repropagationRunning;
        var p = Page("Approve one cine loop — loop_004", "Cardiac A4C › task_01 Batch 01 › loop_004 · this screen approves the loop, nothing wider");

        var statusText = allReviewed ? "✓ All completeness checks passed" : "! Complete all reviewer decisions before approval";
        p.Children.Add(Txt(statusText, 13, true, allReviewed ? _green : _orange));
        p.Children.Add(new Border { Height = 12, Background = Brushes.Transparent });
        p.Children.Add(Txt("COMPLETENESS CHECK", 12, true, _muted));
        foreach (var item in new[]
        {
            ("Every frame carries an annotation", "24 / 24", true),
            ("Every flagged frame has a reviewer decision", $"{_reviewedFlaggedFrames.Count} / 4", _reviewedFlaggedFrames.Count >= 4),
            ("Reviewer and timestamp recorded for each decision", $"{_reviewedFlaggedFrames.Count} / 4", _reviewedFlaggedFrames.Count >= 4),
            ("Origin recorded for every frame", "24 / 24", true),
            ("No propagation run in progress", _repropagationRunning ? "running" : "idle", !_repropagationRunning)
        })
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            AddTo(row, Stack(Txt((item.Item3 ? "✓ " : "! ") + item.Item1, 13, false, item.Item3 ? _text : _orange)), 0);
            AddTo(row, Txt(item.Item2, 12, true, item.Item3 ? _muted : _orange), 1);
            p.Children.Add(Card(row, 10));
        }

        p.Children.Add(Txt("WHERE EACH ANNOTATION CAME FROM", 12, true, _muted));
        var origins = new UniformGrid { Columns = 3 };
        origins.Children.Add(Card(Stack(Txt("4", 28), Txt("Anchor frames — drawn by annotator", 12, false, _muted))));
        origins.Children.Add(Card(Stack(Txt("17", 28), Txt("Propagated · accepted, above threshold", 12, false, _muted))));
        origins.Children.Add(Card(Stack(Txt("3", 28, false, _orange), Txt("Corrected by you after flagging", 12, false, _muted))));
        p.Children.Add(origins);
        p.Children.Add(Txt("After approval, a Manager can export the immutable annotation package from the Manager workflow.", 12, false, _muted));

        p.Children.Add(Txt("COMPLETION IS THREE SEPARATE THINGS", 12, true, _muted));
        p.Children.Add(Card(Stack(
            Txt("Loop      loop_004 — approved by an expert reviewer", 13, true),
            Txt("Task       task_01 Batch 01 — 4 of 12 approved", 13),
            Txt("Dataset    Cardiac A4C — 1 of 5 completed", 13)
        )));

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(Btn("Return to annotator", ReturnWholeSet, false, 46));
        actions.Children.Add(new Border { Width = 10 });
        var approve = Btn(_approved ? "Loop approved" : "Approve loop_004", () =>
        {
            if (!allReviewed)
            {
                MessageBox.Show("Approval is disabled until every flagged frame has a reviewer decision and no propagation run is active.", "EchoWave", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _approved = true;
            MessageBox.Show("Loop approved. Version v2 is now locked. A Manager may now export it.", "EchoWave", MessageBoxButton.OK, MessageBoxImage.Information);
            ShowApproval();
        }, true, 46);
        approve.IsEnabled = !_approved;
        actions.Children.Add(approve);
        p.Children.Add(actions);

        SetContent(Shell("N. More", "Expert Reviewer", p,
            ("My reviews", ShowReviewerReviews),
            ("Review flagged frame", ShowReviewFlagged),
            ("Re-propagation in progress", ShowRepropagation),
            ("Completeness & approval", ShowApproval),
            ("Sign out", ShowSignIn)));
    }

    // ---------- Helpers ----------

    /// <summary>
    /// A propagation job frame by frame: anchors, frames done, the frame being worked on and frames still waiting, with a
    /// count and an estimate of the time left. The model finishes the frames of an interval in frame order, so an
    /// interval's FramesDone are its first inner frames.
    /// </summary>
    private sealed class FrameProgress
    {
        private readonly MainWindow _owner;
        private readonly IReadOnlySet<int> _trusted;
        private readonly int _first, _last;
        private readonly Dictionary<int, (Border Cell, TextBlock Label)> _cells = [];
        private readonly TextBlock _headline, _detail;
        private readonly ProgressBar _bar;
        private readonly bool _onDark;
        private DateTimeOffset? _firstDoneAt;
        private int _firstDoneCount;

        public FrameProgress(MainWindow owner, int frameCount, IEnumerable<int> trusted, (int Start, int End)? range, bool onDark)
        {
            _owner = owner;
            _onDark = onDark;
            _trusted = trusted.ToHashSet();
            (_first, _last) = range ?? (0, frameCount - 1);
            var count = _last - _first + 1;
            var width = Math.Clamp((onDark ? 320.0 : 980.0) / count - 4, 12, 40);
            var strip = new WrapPanel { Margin = new Thickness(0, 10, 0, 6) };
            for (var frame = _first; frame <= _last; frame++)
            {
                var label = new TextBlock
                {
                    Text = width >= 24 ? frame.ToString("00") : "", FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var cell = new Border { Width = width, Height = onDark ? 26 : 34, Margin = new Thickness(0, 0, 4, 4), CornerRadius = new CornerRadius(3), Child = label, BorderThickness = new Thickness(1) };
                _cells[frame] = (cell, label);
                strip.Children.Add(cell);
            }

            var text = onDark ? Brushes.White : owner._text;
            var muted = onDark ? owner.ColorBrush("#CBD5E1") : owner._muted;
            _headline = owner.Txt("Starting…", onDark ? 13 : 20, true, text);
            _detail = owner.Txt("", 12, false, muted);
            _bar = new ProgressBar { Height = 6, Margin = new Thickness(0, 10, 0, 0), Foreground = owner._green, Visibility = onDark ? Visibility.Collapsed : Visibility.Visible };
            var legend = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            foreach (var (name, state) in new[] { ("Anchor", "anchor"), ("Done", "done"), ("Working on it", "working"), ("Waiting", "waiting") })
            {
                var swatch = new Border { Width = 14, Height = 14, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 0, 6, 0), BorderThickness = new Thickness(1) };
                Paint(swatch, null, state);
                legend.Children.Add(swatch);
                var label = owner.Txt(name, 11, false, muted);
                label.Margin = new Thickness(0, 0, 16, 0);
                legend.Children.Add(label);
            }

            View = onDark ? owner.Stack(strip, legend) : owner.Stack(_headline, _detail, _bar, strip, legend);
        }

        public UIElement View { get; }

        public void Update(JobView job)
        {
            var current = job.Intervals.FirstOrDefault(i => i.Status == "Pending");
            foreach (var (frame, (cell, label)) in _cells)
            {
                var interval = job.Intervals.FirstOrDefault(i => i.FramesToFill.Contains(frame));
                var position = interval is null ? -1 : IndexOf(interval.FramesToFill, frame); // frames are done in order
                var state = _trusted.Contains(frame) || interval is null ? "anchor"
                    : interval.Status == "Succeeded" || position < interval.FramesDone ? "done"
                    : interval.Status == "Failed" ? "failed"
                    : job.Status == "Running" && interval == current && position == interval.FramesDone ? "working"
                    : "waiting";
                Paint(cell, label, state);
            }

            var done = job.FramesDone;
            var total = Math.Max(job.FramesTotal, 1);
            _bar.Maximum = total;
            _bar.Value = done;
            _bar.IsIndeterminate = job.Status == "Running" && done == 0;
            if (done > 0 && _firstDoneAt is null)
            {
                (_firstDoneAt, _firstDoneCount) = (DateTimeOffset.UtcNow, done);
            }

            _headline.Text = job.Status switch
            {
                "Queued" => "Waiting for the AI service",
                "Running" when done == 0 => "Tracking the anchors through the video",
                "Running" => $"{done} of {job.FramesTotal} frames done",
                "Succeeded" => $"All {job.FramesTotal} frames done",
                _ => $"Propagation {job.Status.ToLowerInvariant()}",
            };
            var left = "";
            if (job.Status == "Running" && _firstDoneAt is { } since && done > _firstDoneCount)
            {
                var perFrame = (DateTimeOffset.UtcNow - since).TotalSeconds / (done - _firstDoneCount);
                left = $" · about {Math.Max(1, Math.Round(perFrame * (job.FramesTotal - done)))} s left";
            }

            _detail.Text = $"Stretch {Math.Min(job.IntervalsDone + 1, job.IntervalsTotal)} of {job.IntervalsTotal} between anchors{left}";
        }

        private static int IndexOf(IReadOnlyList<int> frames, int frame)
        {
            for (var i = 0; i < frames.Count; i++)
                if (frames[i] == frame) return i;
            return -1;
        }

        private void Paint(Border cell, TextBlock? label, string state)
        {
            var (fill, edge, ink) = state switch
            {
                "anchor" => ("#17181C", "#17181C", "#FFFFFF"),
                "done" => ("#15803D", "#15803D", "#FFFFFF"),
                "working" => ("#2457D6", "#2457D6", "#FFFFFF"),
                "failed" => ("#B91C1C", "#B91C1C", "#FFFFFF"),
                _ => _onDark ? ("#3A3F4B", "#515865", "#CBD5E1") : ("#F3F4F6", "#D7DAE0", "#6B7280"),
            };
            if (_onDark && state == "anchor")
                (fill, edge) = ("#000000", "#9CA3AF");
            cell.Background = _owner.ColorBrush(fill);
            cell.BorderBrush = _owner.ColorBrush(edge);
            if (label is not null)
            {
                label.Foreground = _owner.ColorBrush(ink);
                label.FontWeight = state == "working" ? FontWeights.SemiBold : FontWeights.Normal;
            }
        }
    }

    private static void ShowApiError(Exception error)
    {
        var message = error is ApiException api && !string.IsNullOrWhiteSpace(api.Code)
            ? $"{api.Code}: {api.Message}"
            : error.Message;
        MessageBox.Show(message, "EchoWave API", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private Brush ColorBrush(string hex)
        => (Brush)new BrushConverter().ConvertFrom(hex)!;

    private static ImageSource ImageFromPng(byte[] png)
    {
        using var stream = new MemoryStream(png);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static ImageSource MaskOverlayFromPng(byte[] png)
    {
        using var stream = new MemoryStream(png, writable: false);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var source = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Gray8, null, 0);
        var width = source.PixelWidth;
        var height = source.PixelHeight;
        var gray = new byte[width * height];
        source.CopyPixels(gray, width, 0);
        var pixels = new byte[width * height * 4];
        for (var index = 0; index < gray.Length; index++)
        {
            if (gray[index] < 128) continue;
            var offset = index * 4;
            pixels[offset] = 120;
            pixels[offset + 1] = 226;
            pixels[offset + 2] = 80;
            pixels[offset + 3] = 135;
        }
        var overlay = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        overlay.Freeze();
        return overlay;
    }

    private ImageSource CreateDemoUltrasound()
    {
        const int w = 900;
        const int h = 620;
        var wb = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
        var pixels = new byte[w * h * 4];
        var rnd = new Random(4);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                var dx = (x - w / 2.0) / (w / 2.0);
                var dy = (y - h * 0.52) / (h * 0.7);
                var radial = Math.Sqrt(dx * dx + dy * dy);
                byte gray = (byte)Math.Clamp(28 + (int)(18 * rnd.NextDouble()) + (int)(18 * Math.Max(0, 1 - radial)), 0, 255);
                int idx = (y * w + x) * 4;
                pixels[idx] = gray;
                pixels[idx + 1] = gray;
                pixels[idx + 2] = gray;
                pixels[idx + 3] = 255;
            }
        }
        wb.WritePixels(new Int32Rect(0, 0, w, h), pixels, w * 4, 0);
        return wb;
    }
}

internal static class UiExtensions
{
    public static Border ToBorder(this UIElement element, Brush borderBrush)
        => new()
        {
            Child = element,
            Padding = new Thickness(18, 8, 18, 8),
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
}

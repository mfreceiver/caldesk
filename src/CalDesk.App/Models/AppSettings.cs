namespace CalDesk.App.Models;

public enum WindowMode
{
    Normal,
    Desktop,
    Topmost,
}

/// <summary>Font size scaling tier (S/M/L) applied via DynamicResource font dictionaries.</summary>
public enum FontSizeLevel
{
    Small,
    Medium,
    Large,
}

/// <summary>Theme mode: follow OS, force light, or force dark. Default light (§3.7, decision 10).</summary>
public enum AppThemeMode
{
    FollowSystem,
    Light,
    Dark,
}

public enum ViewMode
{
    Week,
    Month,
}

/// <summary>User-tunable application settings, persisted as JSON in %AppData%\CalDesk.</summary>
public sealed class AppSettings
{
    public WindowMode WindowMode { get; set; } = WindowMode.Normal;

    public bool LockedPosition { get; set; }

    public bool StartWithWindows { get; set; }

    /// <summary>When true, skip remote certificate validation (self-signed / internal CA servers).</summary>
    public bool AcceptInsecureTls { get; set; }

    public double WindowLeft { get; set; } = double.NaN;
    public double WindowTop { get; set; } = double.NaN;

    // T10/C1+D6: 月窗独立位置 (DIU)。原"月窗复用周窗位置"导致锁定场景下月窗被错误
    // 拉到周窗坐标, 退出后亦可能被周窗守卫污染. 月窗与周窗各持独立 Left/Top.
    public double MonthWindowLeft { get; set; } = double.NaN;
    public double MonthWindowTop { get; set; } = double.NaN;
    public string? ScreenDeviceName { get; set; }

    // Physical-pixel origins (Avalonia Window.Position). A pair is used only when both values are
    // present; the four DIP fields above keep being written (pixels / the window's scaling) so the
    // WPF build can still read the settings. Null in files written before the migration.
    public int? WindowLeftPx { get; set; }
    public int? WindowTopPx { get; set; }
    public int? MonthWindowLeftPx { get; set; }
    public int? MonthWindowTopPx { get; set; }

    public int DefaultDurationMinutes { get; set; } = 60;
    public int DefaultReminderMinutes { get; set; } = 15;
    public int SyncIntervalMinutes { get; set; } = 5;

    public Guid? DefaultCalendarId { get; set; }

    public Dictionary<Guid, TodoPreferences> TodoPreferences { get; set; } = [];

    /// <summary>Font size tier; swapped at runtime via <c>App.ApplyFontSize</c>.</summary>
    public FontSizeLevel FontSize { get; set; } = FontSizeLevel.Small;

    /// <summary>Theme mode; swapped at runtime via <c>App.ApplyTheme</c>. Default light.</summary>
    public AppThemeMode Theme { get; set; } = AppThemeMode.Light;

    public ViewMode LastViewMode { get; set; } = ViewMode.Week;

    /// <summary>Workspace form and independent normal-window geometry for each form.</summary>
    public bool WorkspaceCompact { get; set; } = true;
    public WorkspaceGeometry CompactWorkspaceGeometry { get; set; } = new();
    public WorkspaceGeometry ExpandedWorkspaceGeometry { get; set; } = new();
    public bool ExpandedWorkspaceMaximized { get; set; }

    // --- Window-size persistence (used by Task 3: borderless resize + DPI robustness) ---

    /// <summary>Persisted week-window width (DIU). NaN = use default size.</summary>
    public double WindowWidth { get; set; } = double.NaN;

    /// <summary>Persisted week-window height (DIU). NaN = use default size.</summary>
    public double WindowHeight { get; set; } = double.NaN;

    /// <summary>Persisted month-window width (DIU). NaN = use default size.</summary>
    public double MonthWindowWidth { get; set; } = double.NaN;

    /// <summary>Persisted month-window height (DIU). NaN = use default size.</summary>
    public double MonthWindowHeight { get; set; } = double.NaN;
}

/// <summary>Client size in DIPs and origin in physical pixels; null means not yet saved.</summary>
public sealed class WorkspaceGeometry
{
    public double? Width { get; set; }
    public double? Height { get; set; }
    public int? LeftPx { get; set; }
    public int? TopPx { get; set; }
}

/// <summary>Account-scoped task display and write preferences.</summary>
public sealed class TodoPreferences
{
    public string? LastUsedList { get; set; }
    public string? DefaultList { get; set; }
    public bool ShowOnCalendar { get; set; } = true;
    public List<string>? VisibleLists { get; set; }

    /// <summary>Local colour overrides keyed by list remote URL. Absent/null entries mean
    /// "use the colour reported by the server". Added after VisibleLists so older settings.json
    /// files deserialize unchanged with all new collections empty/null.</summary>
    public Dictionary<string, string>? ListColors { get; set; }

    /// <summary>Explicit local display order (remote URLs); unknown lists follow in their
    /// server order. Null keeps the server/URL order for backwards compatibility.</summary>
    public List<string>? ListOrder { get; set; }

    /// <summary>Lists the user explicitly removed from this device (typically after the list
    /// disappeared from the server). Hidden from the workspace and settings until a backend
    /// integration clears the local cache row.</summary>
    public List<string>? RemovedLists { get; set; }
}

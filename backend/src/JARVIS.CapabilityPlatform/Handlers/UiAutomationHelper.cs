using System.Runtime.InteropServices;
using System.Windows.Automation;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// Internal helpers shared by all CAP-UI-xxx handlers.
///
/// Design decisions:
/// - All UIA calls run inside Task.Run to avoid blocking the async pipeline on slow/hung processes.
/// - Window lookup tries exact title match first, then case-insensitive contains.
/// - Element search is scoped: Children of the target window first, then Descendants — avoids
///   scanning the entire desktop tree which can hang on UWP/XAML Islands apps.
/// - Timeout is enforced by the caller via CancellationToken; this helper honours it.
/// </summary>
internal static class UiAutomationHelper
{
    // P/Invoke: GetForegroundWindow — only place we need Win32 directly
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    // ── String → ControlType map (lowercase keys) ────────────────────────────
    private static readonly Dictionary<string, ControlType> _controlTypeMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["button"]        = ControlType.Button,
        ["checkbox"]      = ControlType.CheckBox,
        ["check box"]     = ControlType.CheckBox,
        ["combobox"]      = ControlType.ComboBox,
        ["combo box"]     = ControlType.ComboBox,
        ["edit"]          = ControlType.Edit,
        ["textbox"]       = ControlType.Edit,
        ["text box"]      = ControlType.Edit,
        ["input"]         = ControlType.Edit,
        ["hyperlink"]     = ControlType.Hyperlink,
        ["link"]          = ControlType.Hyperlink,
        ["image"]         = ControlType.Image,
        ["listitem"]      = ControlType.ListItem,
        ["list item"]     = ControlType.ListItem,
        ["list"]          = ControlType.List,
        ["listbox"]       = ControlType.List,
        ["menu"]          = ControlType.Menu,
        ["menubar"]       = ControlType.MenuBar,
        ["menu bar"]      = ControlType.MenuBar,
        ["menuitem"]      = ControlType.MenuItem,
        ["menu item"]     = ControlType.MenuItem,
        ["progressbar"]   = ControlType.ProgressBar,
        ["progress bar"]  = ControlType.ProgressBar,
        ["radiobutton"]   = ControlType.RadioButton,
        ["radio button"]  = ControlType.RadioButton,
        ["radio"]         = ControlType.RadioButton,
        ["scrollbar"]     = ControlType.ScrollBar,
        ["slider"]        = ControlType.Slider,
        ["spinner"]       = ControlType.Spinner,
        ["tab"]           = ControlType.Tab,
        ["tabitem"]       = ControlType.TabItem,
        ["tab item"]      = ControlType.TabItem,
        ["text"]          = ControlType.Text,
        ["label"]         = ControlType.Text,
        ["titlebar"]      = ControlType.TitleBar,
        ["title bar"]     = ControlType.TitleBar,
        ["toolbar"]       = ControlType.ToolBar,
        ["tool bar"]      = ControlType.ToolBar,
        ["tooltip"]       = ControlType.ToolTip,
        ["tree"]          = ControlType.Tree,
        ["treeitem"]      = ControlType.TreeItem,
        ["tree item"]     = ControlType.TreeItem,
        ["window"]        = ControlType.Window,
        ["pane"]          = ControlType.Pane,
        ["group"]         = ControlType.Group,
        ["document"]      = ControlType.Document,
        ["header"]        = ControlType.Header,
        ["headeritem"]    = ControlType.HeaderItem,
        ["table"]         = ControlType.Table,
        ["dataitem"]      = ControlType.DataItem,
        ["datagrid"]      = ControlType.DataGrid,
        ["custom"]        = ControlType.Custom,
    };

    /// <summary>
    /// Returns info about the foreground window using Win32 P/Invoke + UIA.
    /// </summary>
    internal static ActiveWindowInfo GetForegroundWindowInfo()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return new ActiveWindowInfo("(no active window)", "", new BoundsRect(0,0,0,0), 0);

        var sb = new System.Text.StringBuilder(512);
        GetWindowText(hwnd, sb, sb.Capacity);
        var title = sb.ToString();

        GetWindowThreadProcessId(hwnd, out var pid);
        string processName = "";
        try
        {
            var proc = System.Diagnostics.Process.GetProcessById((int)pid);
            processName = proc.ProcessName;
        }
        catch { /* process may have exited */ }

        GetWindowRect(hwnd, out var rect);
        var bounds = new BoundsRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);

        // Also get UIA element for richer info
        string automationId = "";
        string className = "";
        try
        {
            var el = AutomationElement.FromHandle(hwnd);
            automationId = el.Current.AutomationId ?? "";
            className     = el.Current.ClassName    ?? "";
        }
        catch { /* UIA may fail for some system windows */ }

        return new ActiveWindowInfo(title, processName, bounds, (int)pid)
        {
            AutomationId = automationId,
            ClassName    = className
        };
    }

    /// <summary>
    /// Finds a UI element. windowTitle is optional; if null searches all top-level windows.
    /// Returns the first matching element or null.
    /// All UIA work is done inside Task.Run to stay off the calling thread.
    /// Uses iterative tree walking with cooperative cancellation and depth limits.
    /// </summary>
    internal static Task<AutomationElement?> FindElementAsync(
        string? windowTitle, string? name, string? automationId, string? controlType,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            // Build the search condition
            Condition condition = BuildSearchCondition(name, automationId, controlType);

            AutomationElement root = AutomationElement.RootElement;

            // If windowTitle given: scope search to that window's subtree
            if (!string.IsNullOrWhiteSpace(windowTitle))
            {
                var window = FindWindowByTitle(root, windowTitle);
                if (window is null) return null;
                ct.ThrowIfCancellationRequested();
                return FindFirstIterative(window, condition, maxDepth: 15, ct);
            }

            // No window specified: search all top-level windows using TreeWalker
            var walker = TreeWalker.RawViewWalker;
            try
            {
                var win = walker.GetFirstChild(root);
                while (win != null)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var found = FindFirstIterative(win, condition, maxDepth: 15, ct);
                        if (found is not null) return found;
                    }
                    catch (ElementNotAvailableException) { /* window closed mid-scan */ }
                    catch (COMException) { /* some windows block UIA */ }
                    
                    try
                    {
                        win = walker.GetNextSibling(win);
                    }
                    catch (ElementNotAvailableException)
                    {
                        break;
                    }
                }
            }
            catch (ElementNotAvailableException) { }

            return null;
        }, ct);
    }

    /// <summary>
    /// Finds all matching elements within an optional window scope.
    /// Uses iterative tree walking with cooperative cancellation and depth limits to prevent hangs.
    /// </summary>
    internal static Task<List<UiElementInfo>> FindAllElementsAsync(
        string? windowTitle, string? name, string? automationId, string? controlType,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            Condition condition = BuildSearchCondition(name, automationId, controlType);
            AutomationElement root = AutomationElement.RootElement;

            var results = new List<UiElementInfo>();

            if (!string.IsNullOrWhiteSpace(windowTitle))
            {
                var window = FindWindowByTitle(root, windowTitle);
                if (window is null) return results;
                
                try
                {
                    FindAllIterative(window, condition, results, maxDepth: 15, maxResults: 20, ct);
                }
                catch (ElementNotAvailableException) { }
                catch (COMException) { }
            }
            else
            {
                // Enumerate all top-level windows using TreeWalker
                var walker = TreeWalker.RawViewWalker;
                try
                {
                    var win = walker.GetFirstChild(root);
                    while (win != null)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            FindAllIterative(win, condition, results, maxDepth: 15, maxResults: 20, ct);
                            if (results.Count >= 20) return results; // cap results
                        }
                        catch (ElementNotAvailableException) { }
                        catch (COMException) { }
                        
                        try
                        {
                            win = walker.GetNextSibling(win);
                        }
                        catch (ElementNotAvailableException)
                        {
                            break;
                        }
                    }
                }
                catch (ElementNotAvailableException) { }
            }
            return results;
        }, ct);
    }

    /// <summary>Reads the text/value of an element using ValuePattern → TextPattern → Name fallback.</summary>
    internal static string ReadElementText(AutomationElement element)
    {
        // 1. ValuePattern (text boxes, edit fields, combo boxes)
        if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var vp))
            return ((ValuePattern)vp).Current.Value ?? "";

        // 2. TextPattern (rich text, documents)
        if (element.TryGetCurrentPattern(TextPattern.Pattern, out var tp))
        {
            try { return ((TextPattern)tp).DocumentRange.GetText(4096); }
            catch { /* some apps return E_FAIL on DocumentRange */ }
        }

        // 3. Name property (labels, read-only text)
        return element.Current.Name ?? "";
    }

    /// <summary>
    /// Finds an element by navigating a dot-separated path through the UI tree.
    /// Used by SendApplicationCommand to resolve command paths like "File.Open".
    /// Uses TreeWalker instead of blocking FindFirst(Descendants) calls.
    /// </summary>
    internal static Task<AutomationElement?> FindElementByPathAsync(
        AutomationElement root, string[] pathParts, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            AutomationElement? current = root;

            foreach (var part in pathParts)
            {
                ct.ThrowIfCancellationRequested();
                if (current == null) return null;

                var condition = new PropertyCondition(AutomationElement.NameProperty, part);
                
                // Search within the current element using iterative TreeWalker traversal
                // Limit depth to 5 for command navigation (commands are usually shallow)
                var found = FindFirstIterative(current, condition, maxDepth: 5, ct);
                
                if (found == null)
                    return null;
                
                current = found;
            }

            return current != root ? current : null;
        }, ct);
    }

    /// <summary>Returns a summary struct describing a UIA element.</summary>
    internal static UiElementInfo DescribeElement(AutomationElement el)
    {
        try
        {
            var cur = el.Current;
            return new UiElementInfo(
                cur.Name ?? "",
                cur.AutomationId ?? "",
                cur.ControlType?.ProgrammaticName.Replace("ControlType.", "") ?? "",
                cur.ClassName ?? "",
                cur.IsEnabled,
                cur.IsOffscreen,
                ReadElementText(el));
        }
        catch
        {
            return new UiElementInfo("", "", "", "", false, true, "");
        }
    }

    // ── Private helpers ───────────────────────────────────────────────────────

    /// <summary>
    /// Iteratively finds the first element matching condition, with depth limit and cooperative cancellation.
    /// Uses TreeWalker for incremental child traversal instead of blocking FindAll calls.
    /// Note: Individual TreeWalker calls can still block briefly, but are interruptible between siblings.
    /// </summary>
    private static AutomationElement? FindFirstIterative(
        AutomationElement root, Condition condition, int maxDepth, CancellationToken ct)
    {
        var walker = TreeWalker.RawViewWalker;
        var queue = new Queue<(AutomationElement element, int depth)>();
        queue.Enqueue((root, 0));

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (current, depth) = queue.Dequeue();

            try
            {
                // Check if current element matches (skip root itself)
                if (current != root && MatchesCondition(current, condition))
                    return current;

                // Don't go deeper than maxDepth
                if (depth >= maxDepth)
                    continue;

                // Enumerate children using TreeWalker - incremental and cancellable between siblings
                try
                {
                    var child = walker.GetFirstChild(current);
                    while (child != null)
                    {
                        ct.ThrowIfCancellationRequested();
                        queue.Enqueue((child, depth + 1));
                        
                        try
                        {
                            child = walker.GetNextSibling(child);
                        }
                        catch (ElementNotAvailableException)
                        {
                            // Sibling became unavailable - stop sibling traversal for this parent
                            break;
                        }
                    }
                }
                catch (ElementNotAvailableException)
                {
                    // Parent element became unavailable while getting first child - skip entire subtree
                }
            }
            catch (ElementNotAvailableException) { /* element became invalid during match check */ }
            catch (COMException) { /* some elements block UIA access */ }
        }

        return null;
    }

    /// <summary>
    /// Iteratively finds all elements matching condition, with depth and result count limits.
    /// Uses TreeWalker for incremental child traversal instead of blocking FindAll calls.
    /// Note: Individual TreeWalker calls can still block briefly, but are interruptible between siblings.
    /// </summary>
    private static void FindAllIterative(
        AutomationElement root, Condition condition, List<UiElementInfo> results,
        int maxDepth, int maxResults, CancellationToken ct)
    {
        var walker = TreeWalker.RawViewWalker;
        var queue = new Queue<(AutomationElement element, int depth)>();
        queue.Enqueue((root, 0));

        while (queue.Count > 0 && results.Count < maxResults)
        {
            ct.ThrowIfCancellationRequested();
            var (current, depth) = queue.Dequeue();

            try
            {
                // Check if current element matches (skip root itself)
                if (current != root && MatchesCondition(current, condition))
                {
                    results.Add(DescribeElement(current));
                    if (results.Count >= maxResults)
                        return;
                }

                // Don't go deeper than maxDepth
                if (depth >= maxDepth)
                    continue;

                // Enumerate children using TreeWalker - incremental and cancellable between siblings
                try
                {
                    var child = walker.GetFirstChild(current);
                    while (child != null && results.Count < maxResults)
                    {
                        ct.ThrowIfCancellationRequested();
                        queue.Enqueue((child, depth + 1));
                        
                        try
                        {
                            child = walker.GetNextSibling(child);
                        }
                        catch (ElementNotAvailableException)
                        {
                            // Sibling became unavailable - stop sibling traversal for this parent
                            break;
                        }
                    }
                }
                catch (ElementNotAvailableException)
                {
                    // Parent element became unavailable while getting first child - skip entire subtree
                }
            }
            catch (ElementNotAvailableException) { /* element became invalid during match check */ }
            catch (COMException) { /* some elements block UIA access */ }
        }
    }

    /// <summary>
    /// Tests if an element matches a UIA condition without using FindFirst/FindAll.
    /// This is necessary for iterative tree walking.
    /// </summary>
    private static bool MatchesCondition(AutomationElement element, Condition condition)
    {
        if (condition == Condition.TrueCondition)
            return true;

        if (condition == Condition.FalseCondition)
            return false;

        if (condition is PropertyCondition pc)
        {
            try
            {
                var actual = element.GetCurrentPropertyValue(pc.Property);
                if (pc.Property == AutomationElement.NameProperty && pc.Flags.HasFlag(PropertyConditionFlags.IgnoreCase))
                {
                    return actual is string actualStr && pc.Value is string expectedStr &&
                           actualStr.Equals(expectedStr, StringComparison.OrdinalIgnoreCase);
                }
                return MatchesPropertyValue(pc, actual);
            }
            catch { return false; }
        }

        if (condition is AndCondition ac)
        {
            foreach (var sub in ac.GetConditions())
            {
                if (!MatchesCondition(element, sub))
                    return false;
            }
            return true;
        }

        if (condition is OrCondition oc)
        {
            foreach (var sub in oc.GetConditions())
            {
                if (MatchesCondition(element, sub))
                    return true;
            }
            return false;
        }

        if (condition is NotCondition nc)
        {
            return !MatchesCondition(element, nc.Condition);
        }

        // Unknown condition type - fail explicitly
        throw new NotSupportedException(
            $"Condition type '{condition.GetType().Name}' is not supported by iterative tree walking. " +
            "Supported types: TrueCondition, FalseCondition, PropertyCondition, AndCondition, OrCondition, NotCondition.");
    }

    // ── Private helpers ───────────────────────────────────────────────────────

    internal static bool MatchesPropertyValue(PropertyCondition condition, object? actual)
    {
        // UI Automation stores the condition's control type as its numeric ID.
        if (condition.Property == AutomationElement.ControlTypeProperty && actual is ControlType controlType)
            return Equals(controlType.Id, condition.Value);

        return Equals(actual, condition.Value);
    }

    private static Condition BuildSearchCondition(string? name, string? automationId, string? controlType)
    {
        var conditions = new List<Condition>();

        if (!string.IsNullOrWhiteSpace(name))
            conditions.Add(new PropertyCondition(AutomationElement.NameProperty, name,
                PropertyConditionFlags.IgnoreCase));

        if (!string.IsNullOrWhiteSpace(automationId))
            conditions.Add(new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));

        if (!string.IsNullOrWhiteSpace(controlType) &&
            _controlTypeMap.TryGetValue(controlType.Trim(), out var ct))
            conditions.Add(new PropertyCondition(AutomationElement.ControlTypeProperty, ct));

        return conditions.Count switch
        {
            0 => Condition.TrueCondition,
            1 => conditions[0],
            _ => new AndCondition(conditions.ToArray())
        };
    }

    internal static AutomationElement? FindWindowByTitle(AutomationElement root, string title)
    {
        var walker = TreeWalker.RawViewWalker;
        
        // 1. First try exact match using TreeWalker for cancellable enumeration
        try
        {
            var window = walker.GetFirstChild(root);
            while (window != null)
            {
                try
                {
                    var windowName = window.Current.Name;
                    if (!string.IsNullOrEmpty(windowName) && windowName.Equals(title, StringComparison.Ordinal))
                        return window;
                }
                catch (ElementNotAvailableException) { }
                
                try
                {
                    window = walker.GetNextSibling(window);
                }
                catch (ElementNotAvailableException)
                {
                    break;
                }
            }
        }
        catch (ElementNotAvailableException) { }

        // 2. If no exact match, try case-insensitive contains
        try
        {
            var window = walker.GetFirstChild(root);
            while (window != null)
            {
                try
                {
                    var windowName = window.Current.Name;
                    if (!string.IsNullOrEmpty(windowName) && 
                        windowName.Contains(title, StringComparison.OrdinalIgnoreCase))
                        return window;
                }
                catch (ElementNotAvailableException) { }
                
                try
                {
                    window = walker.GetNextSibling(window);
                }
                catch (ElementNotAvailableException)
                {
                    break;
                }
            }
        }
        catch (ElementNotAvailableException) { }
        
        return null;
    }
}

// ── Data transfer records ─────────────────────────────────────────────────────

internal sealed record ActiveWindowInfo(
    string Title, string ProcessName, BoundsRect Bounds, int ProcessId)
{
    public string AutomationId { get; init; } = "";
    public string ClassName    { get; init; } = "";
}

internal sealed record BoundsRect(int X, int Y, int Width, int Height);

internal sealed record UiElementInfo(
    string Name, string AutomationId, string ControlType,
    string ClassName, bool IsEnabled, bool IsOffscreen, string Value);

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

// 读界面、点按钮：列出窗口里可交互的元素 / 按 runtimeId 操作元素 / 窗口截图 / 按截图坐标点击
// 输出都是纯文本，每行一条，字段用 Tab 分隔（字段内部的 Tab/换行替换成空格）
public static class Uia {
  // ---------------- Win32 ----------------
  delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr p, EnumProc f, IntPtr l);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
  [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
  [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
  [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT point);
  [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
  [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int n);
  [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
  [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);
  [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
  [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] static extern void keybd_event(byte k, byte s, uint f, UIntPtr e);
  [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint type);
  [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
  [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
  [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] static extern uint SendInput(uint n, INPUT[] inputs, int size);
  [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
  [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
  [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
  [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);
  [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT v, int size);

  [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
  [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
  [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr extra; }
  [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public MOUSEINPUT mi; }

  public static int OverallBudgetMs = 4000;   // 列元素整体超时（毫秒）
  public static int MaxNodes = 6000;          // 最多访问多少个节点
  public static int ExtraRows = 400;          // 超过 max 以后再多收多少条，用来给出「剩余数量」
  public static int Workers = 4;              // 并行遍历的线程数
  public static int MaxDepth = 60;            // 树最大深度
  public static bool ForceScreenCopy;         // 测试用：强制 Shot 走屏幕拷贝
  public static bool NoValuePattern;          // 测试用：强制 set_text 走剪贴板粘贴
  public static bool IgnoreOffscreen;         // 窗口最小化时置 true：不按屏幕位置过滤元素（UIA 里它们全在屏幕外）
  public static double DocArea;               // 上次遍历里最大的 Document 占窗口面积的比例（判断 Chromium 的页面内容有没有出来）
  public static string Stat = "";             // 调试：上次遍历的统计

  static bool inited;
  // 开启每显示器 DPI 感知（V2），保证 UIA 矩形、窗口矩形、鼠标坐标都是物理像素；必须在碰任何窗口/UIA 之前调用
  static void Init() {
    if (inited) return;
    inited = true;
    try { if (!SetProcessDpiAwarenessContext(new IntPtr(-4))) SetProcessDPIAware(); }
    catch { try { SetProcessDPIAware(); } catch { } }
  }

  static string Clean(string s, int n) {
    if (s == null) return "";
    s = s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
    return s.Length > n ? s.Substring(0, n) : s;
  }

  static string RectStr(Rectangle r) { return r.X + "," + r.Y + "," + r.Width + "," + r.Height; }

  // 窗口可见区域：优先用 DWM 扩展边框（不含 Win10/11 的不可见阴影边），失败再用 GetWindowRect
  static Rectangle Bounds(IntPtr h) {
    RECT r;
    if (DwmGetWindowAttribute(h, 9, out r, Marshal.SizeOf(typeof(RECT))) != 0 || r.R <= r.L) GetWindowRect(h, out r);
    return new Rectangle(r.L, r.T, r.R - r.L, r.B - r.T);
  }

  static string Cls(IntPtr h) { var sb = new StringBuilder(128); GetClassName(h, sb, 128); return sb.ToString(); }

  // 找窗口：可见、无 owner、有标题、没被 DWM 隐藏（别的虚拟桌面/挂起的 UWP）的顶层窗口，按 Z 序取第一个；排除 self 进程
  static IntPtr FindWin(string q, bool exact, uint self, out string name, out string title) {
    IntPtr fh = IntPtr.Zero; string fn = null, ft = null;
    q = (q ?? "").ToLower();
    // 任务栏没有标题，按名字找不到：直接取主屏任务栏（右下角托盘、开始按钮都在里面）
    if (q == "任务栏" || q == "taskbar") {
      fh = FindWindow("Shell_TrayWnd", null);
      name = "explorer"; title = "任务栏";
      return fh;
    }
    // 托盘图标、记事本等老式软件的右键菜单是单独的无标题窗口：取当前弹出的菜单，程序名用菜单所属的软件
    if (q == "菜单" || q == "menu") {
      fh = FindWindow("#32768", null);
      // 不是系统菜单（Wails、WinForms、Qt 等软件自己画的右键菜单，可能带标题）：按 Z 序取最上面一个置顶的工具窗口（WS_EX_TOPMOST | WS_EX_TOOLWINDOW），不太大
      if (fh == IntPtr.Zero) EnumWindows((h, l) => {
        if (!IsWindowVisible(h) || (GetWindowLong(h, -20) & 0x88) != 0x88) return true;
        string c = Cls(h);
        if (c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd") return true;
        uint p; GetWindowThreadProcessId(h, out p);
        if (p == self) return true;
        int cloaked; if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true;
        Rectangle r = Bounds(h), scr = Screen.FromHandle(h).Bounds;
        if (r.Width < 40 || r.Height < 20 || (long)r.Width * r.Height * 2 > (long)scr.Width * scr.Height) return true;
        fh = h;
        return false;
      }, IntPtr.Zero);
      uint mp; GetWindowThreadProcessId(fh, out mp);
      try { name = Process.GetProcessById((int)mp).ProcessName; } catch { name = ""; }
      title = "菜单";
      return fh;
    }
    // 「hwnd:句柄」直接取这个窗口（操作完重读同一个窗口用，标题变了也找得到）
    if (q.StartsWith("hwnd:")) {
      fh = new IntPtr(long.Parse(q.Substring(5)));
      if (!IsWindow(fh)) { name = title = null; return IntPtr.Zero; }
      uint hp; GetWindowThreadProcessId(fh, out hp);
      try { name = Process.GetProcessById((int)hp).ProcessName; } catch { name = ""; }
      var ht = new StringBuilder(256); GetWindowText(fh, ht, 256);
      title = ht.Length > 0 ? ht.ToString() : "菜单";
      return fh;
    }
    var names = new Dictionary<uint, string>();
    EnumWindows((h, l) => {
      if (!IsWindowVisible(h) || GetWindow(h, 4) != IntPtr.Zero) return true;
      var t = new StringBuilder(256); GetWindowText(h, t, 256);
      if (t.Length == 0) return true;
      uint p; GetWindowThreadProcessId(h, out p);
      if (p == self) return true;
      int cloaked; if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true;
      string n;
      if (!names.TryGetValue(p, out n)) { n = ""; try { n = Process.GetProcessById((int)p).ProcessName; } catch { } names[p] = n; }
      string ln = n.ToLower();
      if (exact ? ln != q : !ln.Contains(q) && !t.ToString().ToLower().Contains(q)) return true;
      fh = h; fn = n; ft = t.ToString();
      return false;
    }, IntPtr.Zero);
    // 按名字没找到（例如「网易云」的进程叫 cloudmusic、标题是歌名）：找开始菜单和桌面上名字包含它的快捷方式，按快捷方式指向的程序名再找一次
    if (fh == IntPtr.Zero && !exact && q.Length > 0) {
      var exes = new List<string>();
      try {
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        object shell = Activator.CreateInstance(shellType);
        foreach (var dir in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms, Environment.SpecialFolder.Desktop, Environment.SpecialFolder.CommonDesktopDirectory }) {
          string root = Environment.GetFolderPath(dir);
          if (string.IsNullOrEmpty(root) || !System.IO.Directory.Exists(root)) continue;
          foreach (var lnk in System.IO.Directory.GetFiles(root, "*.lnk", System.IO.SearchOption.AllDirectories)) {
            if (!System.IO.Path.GetFileNameWithoutExtension(lnk).ToLower().Contains(q)) continue;
            object sc = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
            string target = sc.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, sc, null) as string;
            string exe = System.IO.Path.GetFileNameWithoutExtension(target ?? "");
            if (target != null && target.ToLower().EndsWith(".exe") && !exes.Contains(exe)) exes.Add(exe);
          }
        }
      } catch { }
      foreach (var exe in exes) {
        fh = FindWin(exe, true, self, out fn, out ft);
        if (fh != IntPtr.Zero) break;
      }
    }
    name = fn; title = ft;
    return fh;
  }

  const string NoFront = "fail	没能把窗口切到前台，怕按到别的窗口上，没有操作";

  // 切前台：还原最小化；先按一下未分配的 0xE8 绕过前台限制（不要按 Alt，会激活菜单栏吞掉后续按键）
  // 返回前台是不是目标窗口的进程（它弹出的对话框也算），切不过去时不能再发键鼠
  static bool Activate(IntPtr h) {
    if (IsIconic(h)) { ShowWindow(h, 9); Thread.Sleep(250); }
    if (GetForegroundWindow() == h) return true;
    keybd_event(0xE8, 0, 0, UIntPtr.Zero); keybd_event(0xE8, 0, 2, UIntPtr.Zero);
    SetForegroundWindow(h);
    for (int i = 0; i < 10 && GetForegroundWindow() != h; i++) Thread.Sleep(30);
    Thread.Sleep(60);
    uint want, got;
    GetWindowThreadProcessId(h, out want);
    GetWindowThreadProcessId(GetForegroundWindow(), out got);
    return got == want;
  }

  // 在屏幕物理坐标 (x,y) 用鼠标操作，how：click 单击 / double 双击 / right 右键 / hover 悬停 / scroll 滚轮（wheel 格，正数往上）
  // 悬停时鼠标留在那里（移走菜单就收起了），其他操作完把鼠标移回原位
  static void MouseClick(int x, int y, string how, int wheel) {
    POINT old; GetCursorPos(out old);
    SetCursorPos(x, y);
    // 游戏只认真的鼠标移动事件，光改光标位置它不知道鼠标到哪了：原地来回挪 1 像素
    var nudge = new INPUT { type = 0 }; nudge.mi.dwFlags = 0x0001; nudge.mi.dx = 1;
    SendInput(1, new[] { nudge }, Marshal.SizeOf(typeof(INPUT)));
    nudge.mi.dx = -1;
    SendInput(1, new[] { nudge }, Marshal.SizeOf(typeof(INPUT)));
    Thread.Sleep(80);   // 先停一下让悬停生效（CEF 自绘按钮要先收到 hover）
    if (how == "hover") { Thread.Sleep(600); return; }
    if (how == "scroll") {
      var w = new INPUT { type = 0 }; w.mi.dwFlags = 0x0800; w.mi.mouseData = unchecked((uint)(wheel * 120));
      SendInput(1, new[] { w }, Marshal.SizeOf(typeof(INPUT)));
      Thread.Sleep(150);
    }
    for (int i = 0; how != "scroll" && i < (how == "double" ? 2 : 1); i++) {
      var down = new INPUT { type = 0 }; down.mi.dwFlags = how == "right" ? 0x0008u : 0x0002u;
      var up = new INPUT { type = 0 }; up.mi.dwFlags = how == "right" ? 0x0010u : 0x0004u;
      SendInput(1, new[] { down }, Marshal.SizeOf(typeof(INPUT)));
      Thread.Sleep(60);
      SendInput(1, new[] { up }, Marshal.SizeOf(typeof(INPUT)));
      if (i == 0 && how == "double") Thread.Sleep(60);
    }
    Thread.Sleep(120);   // 游戏按帧读鼠标位置，放回去太早会当成在原来的位置松开
    SetCursorPos(old.X, old.Y);
  }

  // 在后台线程里跑，超时没返回就放弃（Invoke 可能因为弹出模态对话框一直不返回；查找也可能很慢）；线程是 MTA + 后台线程，进程退出时不会被它拖住
  static bool RunTimed(Action a, int ms, out Exception ex) {
    Exception err = null;
    var t = new Thread(() => { try { a(); } catch (Exception e) { err = e; } });
    t.SetApartmentState(ApartmentState.MTA); t.IsBackground = true; t.Start();
    bool done = t.Join(ms);
    ex = err;
    return done;
  }

  // Chromium 系窗口里的渲染窗口（CEF/Electron 的顶层类名各不相同，但都带 Chrome_RenderWidgetHostHWND 子窗口）
  static List<IntPtr> RenderHosts(IntPtr h) {
    var r = new List<IntPtr>();
    EnumChildWindows(h, (c, l) => { if (Cls(c) == "Chrome_RenderWidgetHostHWND") r.Add(c); return true; }, IntPtr.Zero);
    return r;
  }

  // ---------------- 列元素 ----------------
  class Row { public int[] Id; public int[] Path; public string Type, Name, State; public int X, Y, W, H; public bool Major; }
  class Node { public AutomationElement E; public int Depth; public int[] Path; }

  static readonly HashSet<string> Interesting = new HashSet<string> {
    "Button", "Hyperlink", "MenuItem", "ListItem", "TabItem", "CheckBox", "RadioButton", "Edit", "ComboBox",
    "Slider", "TreeItem", "SplitButton", "Document", "DataItem", "Spinner"
  };
  // 超过 max 条时优先保留的类型（Text/Custom/Group 等放后面）
  static readonly HashSet<string> MajorTypes = new HashSet<string> {
    "Button", "Hyperlink", "MenuItem", "TabItem", "CheckBox", "RadioButton", "Edit", "ComboBox", "Slider", "TreeItem", "SplitButton", "Spinner"
  };
  // 这些类型不往下找子元素（里面只有文字/图片）
  static readonly HashSet<string> Leaf = new HashSet<string> { "Text", "Image", "ScrollBar", "Thumb", "Separator", "ProgressBar", "Edit", "Slider", "CheckBox", "RadioButton" };
  // 不属于 Interesting 但支持 Invoke/Toggle/SelectionItem 的元素也算可交互（CEF/自绘界面里常见的 Custom/Group/Text）；这些类型除外
  static readonly HashSet<string> NotByPattern = new HashSet<string> { "Window", "Pane", "TitleBar", "ToolBar", "MenuBar", "Menu", "Header", "HeaderItem", "Table", "List", "Tree", "Tab", "StatusBar", "ScrollBar", "Document", "Image" };

  static CacheRequest MakeCache() {
    var cr = new CacheRequest();
    cr.AutomationElementMode = AutomationElementMode.Full;   // 要继续往下找子元素，所以要保留活引用
    cr.TreeFilter = Automation.ControlViewCondition;
    cr.Add(AutomationElement.NameProperty);
    cr.Add(AutomationElement.ControlTypeProperty);
    cr.Add(AutomationElement.BoundingRectangleProperty);
    cr.Add(AutomationElement.IsOffscreenProperty);
    cr.Add(AutomationElement.IsEnabledProperty);
    cr.Add(AutomationElement.RuntimeIdProperty);
    cr.Add(AutomationElement.IsPasswordProperty);
    cr.Add(AutomationElement.IsInvokePatternAvailableProperty);
    cr.Add(AutomationElement.IsTogglePatternAvailableProperty);
    cr.Add(AutomationElement.IsSelectionItemPatternAvailableProperty);
    cr.Add(AutomationElement.IsValuePatternAvailableProperty);
    cr.Add(AutomationElement.IsExpandCollapsePatternAvailableProperty);
    cr.Add(AutomationElement.IsRangeValuePatternAvailableProperty);
    cr.Add(TogglePattern.Pattern); cr.Add(TogglePattern.ToggleStateProperty);
    cr.Add(SelectionItemPattern.Pattern); cr.Add(SelectionItemPattern.IsSelectedProperty);
    cr.Add(ValuePattern.Pattern); cr.Add(ValuePattern.ValueProperty); cr.Add(ValuePattern.IsReadOnlyProperty);
    cr.Add(ExpandCollapsePattern.Pattern); cr.Add(ExpandCollapsePattern.ExpandCollapseStateProperty);
    cr.Add(RangeValuePattern.Pattern); cr.Add(RangeValuePattern.ValueProperty);
    return cr;
  }

  static bool B(AutomationElement e, AutomationProperty p) {
    try { object o = e.GetCachedPropertyValue(p); return o is bool && (bool)o; } catch { return false; }
  }

  static string TypeName(ControlType t) {
    string s = t.ProgrammaticName;
    return s.StartsWith("ControlType.") ? s.Substring(12) : s;
  }

  // 把缓存里的一个元素转成一行；不算可交互元素返回 null
  static Row ToRow(AutomationElement e, string type, Rectangle win, Rectangle screen) {
    string name = e.Cached.Name ?? "";
    bool pat = B(e, AutomationElement.IsInvokePatternAvailableProperty) || B(e, AutomationElement.IsTogglePatternAvailableProperty)
      || B(e, AutomationElement.IsSelectionItemPatternAvailableProperty);
    if (!(Interesting.Contains(type) || (pat && !NotByPattern.Contains(type)))) return null;
    var r = e.Cached.BoundingRectangle;
    if (r.IsEmpty || double.IsInfinity(r.X) || r.Width < 1 || r.Height < 1) return null;
    var rect = new Rectangle((int)Math.Round(r.X), (int)Math.Round(r.Y), (int)Math.Round(r.Width), (int)Math.Round(r.Height));
    if (!IgnoreOffscreen && (!rect.IntersectsWith(win) || !rect.IntersectsWith(screen))) return null;

    var st = new List<string>();
    if (!e.Cached.IsEnabled) st.Add("不可用");
    object p; string val = null;
    if (B(e, AutomationElement.IsTogglePatternAvailableProperty) && e.TryGetCachedPattern(TogglePattern.Pattern, out p)) {
      var ts = ((TogglePattern)p).Cached.ToggleState;
      st.Add(ts == ToggleState.On ? "开" : ts == ToggleState.Off ? "关" : "不确定");
    }
    if (B(e, AutomationElement.IsSelectionItemPatternAvailableProperty) && e.TryGetCachedPattern(SelectionItemPattern.Pattern, out p) && ((SelectionItemPattern)p).Cached.IsSelected) st.Add("选中");
    if (B(e, AutomationElement.IsExpandCollapsePatternAvailableProperty) && e.TryGetCachedPattern(ExpandCollapsePattern.Pattern, out p)) {
      var cs = ((ExpandCollapsePattern)p).Cached.ExpandCollapseState;
      if (cs == ExpandCollapseState.Expanded) st.Add("展开"); else if (cs == ExpandCollapseState.Collapsed) st.Add("折叠");
    }
    // Document/Hyperlink 的 Value 是网址，没有意义，不读
    if (type != "Document" && type != "Hyperlink" && B(e, AutomationElement.IsValuePatternAvailableProperty) && e.TryGetCachedPattern(ValuePattern.Pattern, out p)) {
      var vp = (ValuePattern)p;
      val = B(e, AutomationElement.IsPasswordProperty) ? "***" : vp.Cached.Value;
      if (!string.IsNullOrEmpty(val)) st.Add("值=" + Clean(val, 40));
      if (vp.Cached.IsReadOnly) st.Add("只读");
    } else if (B(e, AutomationElement.IsRangeValuePatternAvailableProperty) && e.TryGetCachedPattern(RangeValuePattern.Pattern, out p)) {
      val = ((RangeValuePattern)p).Cached.Value.ToString("0.##");
      st.Add("值=" + val);
    }
    if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(val) && type != "Edit") return null;
    return new Row { Id = (int[])e.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty), Type = type, Name = Clean(name, 60), State = string.Join(",", st.ToArray()), X = rect.X, Y = rect.Y, W = rect.Width, H = rect.Height, Major = MajorTypes.Contains(type) };
  }

  // 取一个节点的所有屏幕内子元素（屏幕外的整棵跳过），返回访问的子节点个数
  static int Children(Node parent, CacheRequest cr, List<Node> into) {
    AutomationElementCollection kids;
    try { using (cr.Activate()) { kids = parent.E.FindAll(TreeScope.Children, Condition.TrueCondition); } }
    catch (Exception) { return 0; }
    int i = 0;
    foreach (AutomationElement k in kids) {
      int idx = i++;
      // Win11 右键菜单外面那层「弹出窗口」会误报在屏幕外，Window 类型不按这个跳过（里面的菜单项各自判断）
      bool off; try { off = k.Cached.IsOffscreen && k.Cached.ControlType != ControlType.Window; } catch { continue; }
      if (off && !IgnoreOffscreen) continue;
      var path = new int[parent.Path.Length + 1];
      Array.Copy(parent.Path, path, parent.Path.Length); path[path.Length - 1] = idx;
      into.Add(new Node { E = k, Depth = parent.Depth + 1, Path = path });
    }
    return i;
  }

  // 广度优先遍历：超时/超量时已经覆盖了所有浅层元素（工具栏、播放栏这类控件通常比长列表里的内容浅）；
  // 每个节点一次 FindAll(Children) 批量取回子元素及缓存属性；多个 MTA 线程并行取（UIA 每次调用有跨进程延迟，并行能叠加吞吐）；最后按树顺序（Path）排序输出，保证稳定
  static List<Row> Walk(IntPtr h, Rectangle win, Stopwatch sw, int limit, out bool incomplete) {
    var rows = new List<Row>();
    var screen = new Rectangle(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));
    var q = new Queue<Node>();
    var gate = new object();
    var docs = new HashSet<string>();   // 网易云这类 CEF 窗口会把同一个网页文档挂在两处，重复的整棵跳过
    int visited = 0, active = 0; double maxDoc = 0; bool stop = false, inc = false;
    var threads = new List<Thread>();
    ThreadStart work = () => {
      var cr = MakeCache();
      while (true) {
        Node cur = null;
        lock (gate) {
          while (!stop && q.Count == 0 && active > 0) Monitor.Wait(gate, 20);
          if (stop || q.Count == 0) { Monitor.PulseAll(gate); return; }
          if (sw.ElapsedMilliseconds > OverallBudgetMs || visited > MaxNodes || rows.Count >= limit) { stop = true; inc = true; Monitor.PulseAll(gate); return; }
          cur = q.Dequeue(); active++;
        }
        var kids = new List<Node>(); int seen = 0; Row row = null; bool skipKids = false;
        try {
          string type = cur.Depth == 0 ? "Window" : TypeName(cur.E.Cached.ControlType);
          if (type == "Document") { var dr = cur.E.Cached.BoundingRectangle; if (!dr.IsEmpty) lock (gate) maxDoc = Math.Max(maxDoc, dr.Width * dr.Height); }
          if (cur.Depth > 0) row = ToRow(cur.E, type, win, screen);
          if (row != null && type == "Document") { bool dup; lock (gate) dup = !docs.Add(row.Name + "|" + row.W + "," + row.H); if (dup) { row = null; skipKids = true; } }
          if (row != null) row.Path = cur.Path;
          if (!skipKids && cur.Depth < MaxDepth && !Leaf.Contains(type)) seen = Children(cur, cr, kids);
        } catch (Exception) { }
        lock (gate) {
          if (row != null) rows.Add(row);
          foreach (var k in kids) q.Enqueue(k);
          visited += seen; active--; Monitor.PulseAll(gate);
        }
      }
    };
    // 根节点（窗口本身，Depth=0）只展开，不输出；在 MTA 线程里创建
    var rootThread = new Thread(() => {
      try { q.Enqueue(new Node { E = AutomationElement.FromHandle(h), Depth = 0, Path = new int[0] }); } catch (Exception) { }
    });
    rootThread.SetApartmentState(ApartmentState.MTA); rootThread.Start(); rootThread.Join();
    for (int i = 0; i < Workers; i++) { var t = new Thread(work); t.SetApartmentState(ApartmentState.MTA); t.IsBackground = true; t.Start(); threads.Add(t); }
    // 已经在飞的 FindAll 没法取消：最多再等 1.5 秒，等不到就用已经收集到的
    foreach (var t in threads) t.Join((int)Math.Max(100, OverallBudgetMs + 1500 - sw.ElapsedMilliseconds));
    lock (gate) { stop = true; rows = new List<Row>(rows); }
    incomplete = inc;
    rows.Sort((a, b) => {
      for (int i = 0; i < a.Path.Length && i < b.Path.Length; i++) if (a.Path[i] != b.Path[i]) return a.Path[i].CompareTo(b.Path[i]);
      return a.Path.Length.CompareTo(b.Path.Length);
    });
    DocArea = win.Width * win.Height > 0 ? maxDoc / ((double)win.Width * win.Height) : 0;
    Stat = "docArea=" + DocArea.ToString("0.00") + " visited=" + visited + " rows=" + rows.Count + " ms=" + sw.ElapsedMilliseconds + " incomplete=" + incomplete;
    return rows;
  }

  public static string List(string query, bool exact, uint self, int max) {
    Init();
    if (max <= 0) max = 150;
    string name, title;
    IntPtr h = FindWin(query, exact, self, out name, out title);
    if (h == IntPtr.Zero) return "none";
    var win = Bounds(h);
    bool iconic = IsIconic(h);
    IgnoreOffscreen = iconic;
    var sb = new StringBuilder();
    sb.Append("window\t").Append(Clean(name, 100)).Append('\t').Append(Clean(title, 200)).Append('\t').Append(h.ToInt64()).Append('\t').Append(RectStr(win));
    if (iconic) sb.Append("\t最小化");   // 最小化的窗口读不到元素（UIA 里全在屏幕外），不会为此切前台
    sb.Append('\n');
    var sw = Stopwatch.StartNew();
    List<Row> rows = null; bool incomplete = false;
    try {
      var hosts = RenderHosts(h);
      for (int attempt = 0; attempt < 4; attempt++) {
        rows = Walk(h, win, sw, max + ExtraRows, out incomplete);
        // Chromium 系第一次被 UIA 读时无障碍树可能还没开，网页内容（占窗口大半的 Document）出不来：主动给渲染窗口发 WM_GETOBJECT 唤醒，等一下重读（最多三次）
        if (hosts.Count == 0 || iconic || (DocArea >= 0.3 && rows.Count >= 3) || sw.ElapsedMilliseconds > 2500) break;
        IntPtr res;
        foreach (var rh in hosts) SendMessageTimeout(rh, 0x3D, IntPtr.Zero, new IntPtr(-25), 2, 200, out res);
        Thread.Sleep(500);
      }
    } catch (Exception ex) { return "error\t" + Clean(ex.GetType().Name + ": " + ex.Message, 200); }
    // 菜单项排最前：右键菜单挂在窗口树的最后面，元素多时会被截掉，而打开菜单后下一步就是点它；同一个菜单能从两处走到，按 runtimeId 去重
    var seenIds = new HashSet<string>();
    var menus = rows.FindAll(r => r.Type == "MenuItem");
    menus.AddRange(rows.FindAll(r => r.Type != "MenuItem"));
    rows = menus.FindAll(r => seenIds.Add(string.Join(".", Array.ConvertAll(r.Id, x => x.ToString()))));
    var keep = new List<Row>(rows);
    if (keep.Count > max) {
      // 超量：先保留标准可交互类型，剩下的名额再给 Text/Custom/Group 等，最后仍按树顺序输出
      keep = new List<Row>();
      int majors = 0; foreach (var r in rows) if (r.Major) majors++;
      int minorSlots = Math.Max(0, max - majors), minorSeen = 0;
      foreach (var r in rows) {
        if (keep.Count >= max) break;
        if (r.Major) keep.Add(r);
        else if (minorSeen++ < minorSlots) keep.Add(r);
      }
    }
    for (int i = 0; i < keep.Count; i++) {
      var r = keep[i];
      sb.Append(i + 1).Append('\t').Append(string.Join(".", Array.ConvertAll(r.Id, x => x.ToString()))).Append('\t').Append(r.Type).Append('\t')
        .Append(r.Name).Append('\t').Append(r.State).Append('\t').Append(r.X).Append(',').Append(r.Y).Append(',').Append(r.W).Append(',').Append(r.H).Append('\n');
    }
    if (rows.Count > keep.Count || incomplete) sb.Append("more\t").Append(rows.Count - keep.Count).Append(incomplete ? "+" : "").Append('\n');
    return sb.ToString().TrimEnd('\n');
  }

  // ---------------- 按 runtimeId 找回元素并操作 ----------------
  static bool SameId(int[] a, int[] b) {
    if (a == null || b == null || a.Length != b.Length) return false;
    for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
    return true;
  }

  // hint 是 List 给的矩形 "x,y,w,h"（可空），按三步找元素，越往后越慢：
  // 1) ElementFromPoint 取矩形中心的元素，沿父链找 runtimeId 相同的：一次调用就命中；但中心点被别的窗口盖住时取到的是别人，会落空
  // 2) 按矩形引导下降：从窗口根开始，每层只往「矩形包含中心点」的子元素走，约 10~20 次 FindAll 就到，不受别的窗口遮挡影响
  // 3) 整棵树按 RuntimeId 搜索（FindFirst），最慢（网易云这种每个节点十几毫秒的树要十几秒），最多等 5 秒
  // 超时返回 null 并把 timedOut 置 true（调用方要区分「找不到」和「没找完」）
  static AutomationElement FindById(IntPtr h, int[] id, string hint, out bool timedOut) {
    AutomationElement found = null;
    timedOut = false;
    int[] p = null;
    if (!string.IsNullOrEmpty(hint)) { try { p = Array.ConvertAll(hint.Split(','), s => int.Parse(s.Trim())); } catch (Exception) { } }
    if (p != null && p.Length == 4) {
      try {
        var e = AutomationElement.FromPoint(new System.Windows.Point(p[0] + p[2] / 2.0, p[1] + p[3] / 2.0));
        var walker = TreeWalker.ControlViewWalker;
        for (int i = 0; i < 12 && e != null; i++) {   // 中心点上的是最深的元素，目标是它自己或祖先，沿父链最多爬 12 层
          if (SameId(e.GetRuntimeId(), id)) { found = e; break; }
          e = walker.GetParent(e);
        }
      } catch (Exception) { }
      if (found != null) return found;
    }
    var root = AutomationElement.FromHandle(h);
    if (SameId(root.GetRuntimeId(), id)) return root;
    Exception ex;
    if (p != null && p.Length == 4) {
      double cx = p[0] + p[2] / 2.0, cy = p[1] + p[3] / 2.0;
      bool done = RunTimed(() => {
        var cr = new CacheRequest(); cr.TreeFilter = Automation.ControlViewCondition;
        cr.Add(AutomationElement.RuntimeIdProperty); cr.Add(AutomationElement.BoundingRectangleProperty);
        var q = new Queue<AutomationElement>(); q.Enqueue(root);
        var sw = Stopwatch.StartNew();
        while (q.Count > 0 && found == null && sw.ElapsedMilliseconds < 4000) {
          var cur = q.Dequeue();
          AutomationElementCollection kids;
          using (cr.Activate()) kids = cur.FindAll(TreeScope.Children, Condition.TrueCondition);
          foreach (AutomationElement k in kids) {
            if (SameId((int[])k.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty), id)) { found = k; return; }
            var r = k.Cached.BoundingRectangle;
            if (!r.IsEmpty && r.Contains(cx, cy)) q.Enqueue(k);
          }
        }
      }, 4500, out ex);
      if (found != null) return found;
    }
    timedOut = !RunTimed(() => { found = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.RuntimeIdProperty, id)); }, 5000, out ex);
    return found;
  }

  public static string Act(long hwnd, string rid, string action, string text) { return Act(hwnd, rid, action, text, null); }

  public static string Act(long hwnd, string rid, string action, string text, string hint) {
    Init();
    try {
      IntPtr h = new IntPtr(hwnd);
      if (!IsWindow(h)) return "gone";
      // 滚动不指定元素时在窗口中间滚；text 是滚几格（正数往上）
      if (rid == "" && action == "scroll") {
        var wb = Bounds(h);
        if (!Activate(h)) return NoFront;
        MouseClick(wb.X + wb.Width / 2, wb.Y + wb.Height / 2, "scroll", int.Parse(text));
        return "ok\t窗口中间滚动";
      }
      int[] id = Array.ConvertAll(rid.Split('.'), s => int.Parse(s));
      bool timedOut;
      var el = FindById(h, id, hint, out timedOut);
      if (el == null) return timedOut ? "fail	查找元素超时（界面太大；建议先让窗口露出来，并带上 List 给的矩形再试）" : "gone";
      Exception ex = null;
      // 右键、双击、悬停、滚动：直接用鼠标在元素中心操作
      if (action == "right" || action == "double" || action == "hover" || action == "scroll") {
        var mr = el.Current.BoundingRectangle;
        if (mr.IsEmpty || double.IsInfinity(mr.X) || mr.Width < 1 || mr.Height < 1 || el.Current.IsOffscreen) return "fail\t元素不在屏幕上，没法用鼠标";
        int mx = (int)Math.Round(mr.X + mr.Width / 2), my = (int)Math.Round(mr.Y + mr.Height / 2);
        if (!Activate(h)) return NoFront;
        MouseClick(mx, my, action, action == "scroll" ? int.Parse(text) : 0);
        return "ok\t鼠标(" + mx + "," + my + ")";
      }
      if (action == "click") {
        object p;
        if (el.TryGetCurrentPattern(InvokePattern.Pattern, out p)) {
          bool done = RunTimed(() => ((InvokePattern)p).Invoke(), 3000, out ex);
          if (ex == null) return done ? "ok\tInvokePattern" : "ok\tInvokePattern（3 秒没返回，可能弹出了对话框）";
        }
        if (el.TryGetCurrentPattern(TogglePattern.Pattern, out p)) {
          RunTimed(() => ((TogglePattern)p).Toggle(), 3000, out ex);
          if (ex == null) return "ok\tTogglePattern";
        }
        if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out p)) {
          RunTimed(() => ((SelectionItemPattern)p).Select(), 3000, out ex);
          if (ex == null) return "ok\tSelectionItemPattern";
        }
        if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out p)) {
          var ec = (ExpandCollapsePattern)p;
          RunTimed(() => { if (ec.Current.ExpandCollapseState == ExpandCollapseState.Expanded) ec.Collapse(); else ec.Expand(); }, 3000, out ex);
          if (ex == null) return "ok\tExpandCollapsePattern";
        }
        // 都没有（或都失败）：切前台后用鼠标点元素中心
        var r = el.Current.BoundingRectangle;
        if (r.IsEmpty || double.IsInfinity(r.X) || r.Width < 1 || r.Height < 1 || el.Current.IsOffscreen) return "fail\t元素不在屏幕上，没法鼠标点击";
        int cx = (int)Math.Round(r.X + r.Width / 2), cy = (int)Math.Round(r.Y + r.Height / 2);
        if (!Activate(h)) return NoFront;
        MouseClick(cx, cy, "click", 0);
        return "ok\t鼠标点击(" + cx + "," + cy + ")";
      }
      if (action == "set_text") {
        object p;
        if (!NoValuePattern && el.TryGetCurrentPattern(ValuePattern.Pattern, out p) && !((ValuePattern)p).Current.IsReadOnly) {
          RunTimed(() => ((ValuePattern)p).SetValue(text ?? ""), 3000, out ex);
          if (ex == null) return "ok\tValuePattern";
        }
        // 不支持 ValuePattern（或设置失败）：聚焦后 Ctrl+A 全选，用剪贴板粘贴，粘贴完恢复原剪贴板
        if (!Activate(h)) return NoFront;
        el.SetFocus();
        Thread.Sleep(80);
        string how = null;
        var t = new Thread(() => {
          IDataObject old = null;
          bool readOk = true;
          // GetDataObject 返回的是活的剪贴板代理，写入新内容后旧数据就没了，所以要把每种格式的数据先复制出来
          try {
            var live = Clipboard.GetDataObject();
            if (live != null) { old = new DataObject(); foreach (string f in live.GetFormats(false)) { try { object d = live.GetData(f, false); if (d != null) old.SetData(f, false, d); } catch { } } }
          } catch { readOk = false; }
          // 读不到原来的剪贴板（被别的程序占着）就不粘贴，免得粘贴完把用户的剪贴板清空
          if (!readOk) { how = "fail	剪贴板被别的程序占着，没有粘贴"; return; }
          try {
            Clipboard.SetText(text ?? "");
            keybd_event(0x11, 0, 0, UIntPtr.Zero); keybd_event(0x41, 0, 0, UIntPtr.Zero); keybd_event(0x41, 0, 2, UIntPtr.Zero); keybd_event(0x11, 0, 2, UIntPtr.Zero);
            Thread.Sleep(60);
            keybd_event(0x11, 0, 0, UIntPtr.Zero); keybd_event(0x56, 0, 0, UIntPtr.Zero); keybd_event(0x56, 0, 2, UIntPtr.Zero); keybd_event(0x11, 0, 2, UIntPtr.Zero);
            Thread.Sleep(250);   // 等目标程序读完剪贴板再恢复
            how = "ok\t剪贴板粘贴";
          } catch (Exception e2) { how = "fail\t" + Clean(e2.Message, 120); }
          try { if (old != null) Clipboard.SetDataObject(old, true); else Clipboard.Clear(); } catch { }
        });
        t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(5000);
        return how ?? "fail\t粘贴超时";
      }
      if (action == "focus") {
        el.SetFocus();
        return "ok\tSetFocus";
      }
      return "fail\t不支持的 action: " + action;
    } catch (ElementNotAvailableException) { return "gone"; }
    catch (Exception ex) { return "fail\t" + Clean(ex.GetType().Name + ": " + ex.Message, 200); }
  }

  // ---------------- 截图 + 按坐标点击 ----------------
  static bool IsBlack(Bitmap bmp) {
    for (int i = 0; i < 20; i++)
      for (int j = 0; j < 20; j++) {
        var c = bmp.GetPixel((bmp.Width - 1) * i / 19, (bmp.Height - 1) * j / 19);
        if (c.R > 2 || c.G > 2 || c.B > 2) return false;
      }
    return true;
  }

  public static string Shot(long hwnd, string path, int maxSide) { return Shot(hwnd, path, maxSide, 0, 0, 0); }

  // 放大截图：zoom > 0 时只截以 (cx, cy)（占窗口宽高的比例）为中心、宽高各占 zoom 的一块原始分辨率区域，输出末尾多一列裁剪区域（占窗口的比例 左,上,宽,高）
  public static string Shot(long hwnd, string path, int maxSide, double cx, double cy, double zoom) { return Shot(hwnd, path, maxSide, cx, cy, zoom, false); }
  public static string Shot(long hwnd, string path, int maxSide, double cx, double cy, double zoom, bool foregroundOnly) {
    Init();
    try {
      IntPtr h = new IntPtr(hwnd);
      if (!IsWindow(h)) return "gone";
      if (foregroundOnly && GetForegroundWindow() != h) return "background";
      if (maxSide <= 0) maxSide = 1280;
      if (IsIconic(h)) {
        if (foregroundOnly) return "background";
        ShowWindow(h, 9); Thread.Sleep(300);   // 最小化的窗口没法截，先还原
      }
      var vb = Bounds(h);
      RECT wr; GetWindowRect(h, out wr);
      if (vb.Width < 1 || vb.Height < 1) return "fail\t窗口大小为 0";
      string method = "PrintWindow";
      Bitmap bmp = null;
      using (var full = new Bitmap(wr.R - wr.L, wr.B - wr.T)) {
        using (var g = Graphics.FromImage(full)) { IntPtr dc = g.GetHdc(); PrintWindow(h, dc, 2); g.ReleaseHdc(dc); }
        // 裁掉 GetWindowRect 里的不可见阴影边，只留可见区域
        var crop = Rectangle.Intersect(new Rectangle(vb.X - wr.L, vb.Y - wr.T, vb.Width, vb.Height), new Rectangle(0, 0, full.Width, full.Height));
        if (crop.Width > 0 && crop.Height > 0) bmp = full.Clone(crop, PixelFormat.Format32bppRgb);
      }
      if (bmp == null || ForceScreenCopy || IsBlack(bmp)) {
        // PrintWindow 全黑（GPU 合成的窗口常见）：退回屏幕拷贝，要先切到前台，否则拷到的是遮住它的别的窗口
        if (bmp != null) bmp.Dispose();
        if (foregroundOnly) { if (GetForegroundWindow() != h || IsIconic(h)) return "background"; }
        else { if (!Activate(h)) return NoFront; Thread.Sleep(150); }
        vb = Bounds(h);
        bmp = new Bitmap(vb.Width, vb.Height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(vb.X, vb.Y, 0, 0, vb.Size);
        method = "CopyFromScreen";
      }
      string region = "";
      if (zoom > 0) {
        // 区域至少 480 像素宽（小窗口就整个截），宽高比和窗口一样，靠边时整体挪回窗口里
        int cw = Math.Min(bmp.Width, Math.Max((int)(bmp.Width * zoom), 480)), ch = Math.Max(1, cw * bmp.Height / bmp.Width);
        int cl = Math.Min(Math.Max((int)(cx * bmp.Width) - cw / 2, 0), bmp.Width - cw), ct = Math.Min(Math.Max((int)(cy * bmp.Height) - ch / 2, 0), bmp.Height - ch);
        var part = bmp.Clone(new Rectangle(cl, ct, cw, ch), PixelFormat.Format32bppRgb);
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        region = string.Format(inv, "\t{0:0.000000},{1:0.000000},{2:0.000000},{3:0.000000}", (double)cl / bmp.Width, (double)ct / bmp.Height, (double)cw / bmp.Width, (double)ch / bmp.Height);
        bmp.Dispose();
        bmp = part;
      }
      double scale = Math.Min(1.0, (double)maxSide / Math.Max(bmp.Width, bmp.Height));
      int w = Math.Max(1, (int)Math.Round(bmp.Width * scale)), hh = Math.Max(1, (int)Math.Round(bmp.Height * scale));
      using (bmp) {
        if (foregroundOnly && (GetForegroundWindow() != h || IsIconic(h))) return "background";
        using (var small = new Bitmap(w, hh, PixelFormat.Format24bppRgb)) {
          using (var g = Graphics.FromImage(small)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(bmp, 0, 0, w, hh); }
          ImageCodecInfo jpg = null;
          foreach (var c in ImageCodecInfo.GetImageEncoders()) if (c.MimeType == "image/jpeg") jpg = c;
          var ep = new EncoderParameters(1); ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 80L);
          small.Save(path, jpg, ep);
        }
      }
      return "shot\t" + w + "\t" + hh + "\t" + RectStr(vb) + "\t" + method + region;
    } catch (Exception ex) { return "fail\t" + Clean(ex.GetType().Name + ": " + ex.Message, 200); }
  }

  public static string ClickAt(long hwnd, int x, int y, int imgW, int imgH, string how) { return ClickAt(hwnd, x, y, imgW, imgH, how, 0, null, null); }
  public static string ClickAt(long hwnd, int x, int y, int imgW, int imgH, string how, int owner, string flag, string shotRect) {
    Init();
    try {
      IntPtr h = new IntPtr(hwnd);
      if (!IsWindow(h)) return "gone";
      if (imgW < 1 || imgH < 1) return "fail\t图片宽高无效";
      if (flag != null) {
        string state = FlowWindow(hwnd, owner, flag);
        if (state != "ok") return state;
      } else if (!Activate(h)) return NoFront;
      var vb = Bounds(h);
      if (vb.Width < 1 || vb.Height < 1) return "fail\t窗口大小为 0";
      // 窗口宽高比和截图时对不上：窗口大小变了，按截图换算会点偏，要求重新截图
      double ra = (double)vb.Width / vb.Height, rb = (double)imgW / imgH;
      if (Math.Abs(ra - rb) / rb > 0.02) return "changed";
      int sx = vb.X + (int)Math.Round(x * (double)vb.Width / imgW), sy = vb.Y + (int)Math.Round(y * (double)vb.Height / imgH);
      if (flag != null) {
        if (shotRect != RectStr(vb) || x < 0 || y < 0 || x >= imgW || y >= imgH) return "changed";
        var point = new POINT { X = sx, Y = sy };
        POINT old; GetCursorPos(out old);
        SetCursorPos(sx, sy);
        try {
          // 游戏只认真的鼠标移动事件：原地来回挪 1 像素
          var nudge = new INPUT { type = 0 }; nudge.mi.dwFlags = 0x0001; nudge.mi.dx = 1;
          SendInput(1, new[] { nudge }, Marshal.SizeOf(typeof(INPUT)));
          nudge.mi.dx = -1;
          SendInput(1, new[] { nudge }, Marshal.SizeOf(typeof(INPUT)));
          Thread.Sleep(80);
          string state = FlowWindow(hwnd, owner, flag);
          if (state != "ok") return state;
          if (shotRect != RectStr(Bounds(h))) return "changed";
          if (GetAncestor(WindowFromPoint(point), 2) != h) return "fail\t目标被别的窗口盖住";
          POINT now; GetCursorPos(out now);
          if (Math.Abs(now.X - sx) > 2 || Math.Abs(now.Y - sy) > 2) return "fail\t鼠标已经移开";
          var down = new INPUT { type = 0 }; down.mi.dwFlags = 0x0002;
          var up = new INPUT { type = 0 }; up.mi.dwFlags = 0x0004;
          int size = Marshal.SizeOf(typeof(INPUT));
          if (SendInput(1, new[] { down }, size) != 1) return "fail\t鼠标按下失败";
          try { Thread.Sleep(60); } finally { SendInput(1, new[] { up }, size); }
          Thread.Sleep(120);   // 游戏按帧读鼠标位置，放回去太早会当成在原来的位置松开
          return "ok";
        } finally {
          POINT now; GetCursorPos(out now);
          if (GetForegroundWindow() == h && Math.Abs(now.X - sx) <= 2 && Math.Abs(now.Y - sy) <= 2) SetCursorPos(old.X, old.Y);
        }
      }
      // 点击前后各截一次窗口，都缩成 64×64（每格是一块区域的平均色，细的文字变了也看得出），比有几格颜色变了，返回百分比；窗口没了返回 closed
      // 用 PrintWindow 只截窗口自己，不受盖在上面的桌宠动画等干扰；全黑（GPU 合成的窗口）时退回屏幕拷贝
      Func<Bitmap> grab = () => {
        RECT wr; GetWindowRect(h, out wr);
        var small = new Bitmap(64, 64, PixelFormat.Format32bppRgb);
        using (var b = new Bitmap(Math.Max(1, wr.R - wr.L), Math.Max(1, wr.B - wr.T), PixelFormat.Format32bppRgb)) {
          using (var g = Graphics.FromImage(b)) { IntPtr dc = g.GetHdc(); PrintWindow(h, dc, 2); g.ReleaseHdc(dc); }
          if (IsBlack(b)) using (var g = Graphics.FromImage(b)) g.CopyFromScreen(wr.L, wr.T, 0, 0, b.Size);
          using (var g = Graphics.FromImage(small)) { g.InterpolationMode = InterpolationMode.HighQualityBilinear; g.DrawImage(b, 0, 0, 64, 64); }
        }
        return small;
      };
      using (var before = grab()) {
        MouseClick(sx, sy, how, 0);
        Thread.Sleep(700);
        if (!IsWindow(h) || !IsWindowVisible(h)) return "ok\t" + sx + "," + sy + "\tclosed";
        int diff = 0;
        using (var after = grab())
          for (int i = 0; i < 64; i++)
            for (int j = 0; j < 64; j++) {
              Color a = before.GetPixel(i, j), c = after.GetPixel(i, j);
              if (Math.Abs(a.R - c.R) + Math.Abs(a.G - c.G) + Math.Abs(a.B - c.B) > 12) diff++;
            }
        return "ok\t" + sx + "," + sy + "\t" + (diff * 100 / (64 * 64));
      }
    } catch (Exception ex) { return "fail\t" + Clean(ex.GetType().Name + ": " + ex.Message, 200); }
  }

  // 只找窗口不读元素，输出格式同 List 的第一行；没找到输出 none
  public static string Find(string query, bool exact, uint self) { return Find(query, exact, self, false); }
  public static string Find(string query, bool exact, uint self, bool withOwner) {
    Init();
    string name, title;
    IntPtr h = FindWin(query, exact, self, out name, out title);
    if (h == IntPtr.Zero) return "none";
    uint owner;
    GetWindowThreadProcessId(h, out owner);
    return "window\t" + Clean(name, 100) + "\t" + Clean(title, 200) + "\t" + h.ToInt64() + "\t" + RectStr(Bounds(h))
      + (withOwner ? "\t" + owner : "");
  }

  // 窗口操作：minimize / maximize / restore / close（发关闭消息，和点右上角叉一样）/ top / untop（置顶、取消置顶）/ move（挪到下一块屏幕，位置按比例）
  // 输出「ok<Tab>进程名<Tab>标题」；没找到 none；不能操作或失败 fail<Tab>原因
  public static string WinOp(string query, bool exact, uint self, string op) {
    Init();
    string name, title;
    IntPtr h = FindWin(query, exact, self, out name, out title);
    if (h == IntPtr.Zero) return "none";
    string c = Cls(h);
    if (c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd" || c == "Progman" || c == "WorkerW" || c == "#32768") return "fail\t任务栏、桌面和菜单不能这样操作";
    string ok = "ok\t" + Clean(name, 100) + "\t" + Clean(title, 200);
    if (op == "minimize") ShowWindow(h, 6);
    else if (op == "maximize") ShowWindow(h, 3);
    else if (op == "restore") ShowWindow(h, 9);
    else if (op == "close") PostMessage(h, 0x10, IntPtr.Zero, IntPtr.Zero);
    else if (op == "top" || op == "untop") SetWindowPos(h, new IntPtr(op == "top" ? -1 : -2), 0, 0, 0, 0, 0x13);
    else if (op == "move") {
      Screen[] all = Screen.AllScreens;
      if (all.Length < 2) return "fail\t只有一块屏幕";
      Screen cur = Screen.FromHandle(h);
      int i = 0;
      while (i < all.Length && all[i].DeviceName != cur.DeviceName) i++;
      Rectangle a = cur.WorkingArea, b = all[(i + 1) % all.Length].WorkingArea;
      // 最大化 / 最小化的窗口先还原再挪，挪完再最大化回去
      bool max = IsZoomed(h);
      if (max || IsIconic(h)) { ShowWindow(h, 9); Thread.Sleep(150); }
      RECT r; GetWindowRect(h, out r);
      int w = Math.Min(r.R - r.L, b.Width), hh = Math.Min(r.B - r.T, b.Height);
      int x = b.X + (int)((long)(r.L - a.X) * b.Width / Math.Max(a.Width, 1)), y = b.Y + (int)((long)(r.T - a.Y) * b.Height / Math.Max(a.Height, 1));
      x = Math.Max(b.X, Math.Min(x, b.Right - w)); y = Math.Max(b.Y, Math.Min(y, b.Bottom - hh));
      SetWindowPos(h, IntPtr.Zero, x, y, w, hh, 0x14);
      if (max) ShowWindow(h, 3);
    }
    else return "fail\t不支持的操作：" + op;
    return ok;
  }

  // 往窗口按键：vks 为逗号分隔的虚拟键码，按顺序全部按下，停 holdMs 毫秒再倒序松开，重复 times 次；mode down 只按下不松开（一直按住），up 只松开
  // 带扫描码发送，游戏也能收到；输出「ok<Tab>进程名<Tab>标题」，没找到窗口输出 none
  public static string Keys(string query, bool exact, uint self, string vks, int times, int holdMs, string mode) { return Keys(query, exact, self, vks, times, holdMs, mode, 0, null); }
  public static string Keys(string query, bool exact, uint self, string vks, int times, int holdMs, string mode, int owner, string flag) {
    Init();
    string name, title;
    IntPtr h = FindWin(query, exact, self, out name, out title);
    if (h == IntPtr.Zero) return flag == null ? "none" : "gone";
    if (flag == null && !Activate(h)) return NoFront;
    byte[] codes = Array.ConvertAll(vks.Split(','), byte.Parse);
    // 方向键、Insert/Delete/Home/End/PgUp/PgDn、Win、菜单键是扩展键，要带 KEYEVENTF_EXTENDEDKEY，否则会被当成小键盘
    byte[] ext = { 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0x5B, 0x5C, 0x5D, 0x6F, 0xA3, 0xA5 };
    Action<byte, bool> send = (k, up) => keybd_event(k, (byte)MapVirtualKey(k, 0), (up ? 2u : 0u) | (Array.IndexOf(ext, k) >= 0 ? 1u : 0u), UIntPtr.Zero);
    if (flag != null) {
      bool sent = false;
      for (int i = 0; i < times; i++) {
        int pressed = 0;
        try {
          foreach (byte k in codes) {
            string state = FlowWindow(h.ToInt64(), owner, flag);
            if (state != "ok") return sent && state == "background" ? "interrupted" : state;
            send(k, false); pressed++; sent = true;
            Thread.Sleep(30);
          }
          for (int remaining = Math.Max(holdMs, 40); remaining > 0; remaining -= 50) {
            string state = FlowWindow(h.ToInt64(), owner, flag);
            if (state != "ok") return state == "background" ? "interrupted" : state;
            Thread.Sleep(Math.Min(remaining, 50));
          }
        } finally {
          for (int j = pressed - 1; j >= 0; j--) send(codes[j], true);
        }
        Thread.Sleep(60);
      }
      return "ok";
    }
    for (int i = 0; i < (mode == "press" ? times : 1); i++) {
      if (mode != "up") foreach (byte k in codes) { send(k, false); Thread.Sleep(30); }
      if (mode == "down") break;
      if (mode == "press") Thread.Sleep(Math.Max(holdMs, 40));
      for (int j = codes.Length - 1; j >= 0; j--) { send(codes[j], true); Thread.Sleep(20); }
      Thread.Sleep(60);
    }
    return "ok\t" + Clean(name, 100) + "\t" + Clean(title, 200);
  }

  // 在鼠标当前位置按鼠标键（不移动鼠标）：button left / right / middle；mode click 单击 times 次、hold 按住 holdMs 毫秒再松开、down 一直按住不松、up 松开
  public static string Mouse(string button, string mode, int times, int holdMs, int dx, int dy) {
    Init();
    if (mode == "move") {
      // 相对移动（游戏里是转视角）：分成每步不超过 40 的小段，约 10 毫秒一步，一下子挪太远有的游戏会丢掉
      int steps = Math.Max(1, (Math.Max(Math.Abs(dx), Math.Abs(dy)) + 39) / 40), mx = 0, my = 0;
      for (int i = 1; i <= steps; i++) {
        var m = new INPUT { type = 0 }; m.mi.dwFlags = 0x0001; m.mi.dx = dx * i / steps - mx; m.mi.dy = dy * i / steps - my;
        mx += m.mi.dx; my += m.mi.dy;
        SendInput(1, new[] { m }, Marshal.SizeOf(typeof(INPUT)));
        Thread.Sleep(10);
      }
      POINT q; GetCursorPos(out q);
      return "ok\t" + q.X + "," + q.Y;
    }
    uint down = button == "right" ? 0x0008u : button == "middle" ? 0x0020u : 0x0002u;
    Action<uint> send = f => { var input = new INPUT { type = 0 }; input.mi.dwFlags = f; SendInput(1, new[] { input }, Marshal.SizeOf(typeof(INPUT))); };
    for (int i = 0; i < (mode == "click" ? times : 1); i++) {
      if (mode != "up") send(down);
      if (mode == "down") break;
      if (mode != "up") Thread.Sleep(mode == "hold" ? holdMs : 35);
      // 松开的标志位正好是按下的两倍
      send(down * 2);
      Thread.Sleep(60);
    }
    POINT p; GetCursorPos(out p);
    return "ok\t" + p.X + "," + p.Y;
  }

  // 后台连点 / 连按：vks 为空时每隔 intervalMs 毫秒在鼠标位置点一下 button，否则往 query 窗口按一下 vks 的键；flag 文件被删、桌宠进程 self 退出或跑满 maxMs 毫秒时停
  // 前台是桌宠自己（用户在和她说话）时先不点不按，按键时前台不是目标窗口也先不按，免得按到别的窗口；输出「ok<Tab>点了几下<Tab>进程名<Tab>标题」，没找到窗口输出 none
  public static string Repeat(string flag, uint self, string button, string query, bool exact, string vks, int intervalMs, int maxMs) {
    Init();
    IntPtr h = IntPtr.Zero;
    string name = "", title = "";
    byte[] codes = null;
    if (vks != "") {
      h = FindWin(query, exact, self, out name, out title);
      if (h == IntPtr.Zero) return "none";
      if (!Activate(h)) return NoFront;
      codes = Array.ConvertAll(vks.Split(','), byte.Parse);
    }
    byte[] ext = { 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0x5B, 0x5C, 0x5D, 0x6F, 0xA3, 0xA5 };
    Action<byte, bool> key = (k, up) => keybd_event(k, (byte)MapVirtualKey(k, 0), (up ? 2u : 0u) | (Array.IndexOf(ext, k) >= 0 ? 1u : 0u), UIntPtr.Zero);
    uint down = button == "right" ? 0x0008u : button == "middle" ? 0x0020u : 0x0002u;
    Action<uint> mouse = f => { var input = new INPUT { type = 0 }; input.mi.dwFlags = f; SendInput(1, new[] { input }, Marshal.SizeOf(typeof(INPUT))); };
    var watch = Stopwatch.StartNew();
    int count = 0;
    while (watch.ElapsedMilliseconds < maxMs && System.IO.File.Exists(flag)) {
      try { if (Process.GetProcessById((int)self).HasExited) break; } catch { break; }
      IntPtr fg = GetForegroundWindow();
      uint fp; GetWindowThreadProcessId(fg, out fp);
      if (fp != self && (codes == null || fg == h)) {
        if (codes == null) {
          mouse(down); Thread.Sleep(30); mouse(down * 2);
        } else {
          foreach (byte k in codes) { key(k, false); Thread.Sleep(20); }
          Thread.Sleep(40);
          for (int j = codes.Length - 1; j >= 0; j--) key(codes[j], true);
        }
        count++;
      }
      Thread.Sleep(intervalMs);
    }
    return "ok\t" + count + "\t" + Clean(name, 100) + "\t" + Clean(title, 200);
  }

  public static string FlowWindow(long hwnd, int owner, string flag) {
    if (!System.IO.File.Exists(flag)) return "stopped";
    var h = new IntPtr(hwnd);
    uint pid;
    GetWindowThreadProcessId(h, out pid);
    if (pid == 0 || pid != (uint)owner || !IsWindowVisible(h)) return "gone";
    return GetForegroundWindow() == h && !IsIconic(h) ? "ok" : "background";
  }
}

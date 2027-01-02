using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Controls.Primitives;
using System.Windows.Shapes;
using Microsoft.Win32;
using SFDB_1.Fluid;

namespace SFDB_1;

public partial class MainWindow : Window
{
    readonly Sketch sketch = new();
    enum Tool { Line, Polyline, Rect, Circle, Arc, Ellipse, Spline, Bezier, Snap, Trim, Port, Gate, Eraser }
    Tool tool = Tool.Line;

    // линии: сегмент + его View; зоны: зона + View
    readonly Dictionary<LineSeg, Polyline> lineViews = new();
    readonly Dictionary<FlowZone, Rectangle> zoneViews = new();
    readonly Dictionary<SketchSegment, Shape> segmentViews = new();

    Point? pending;
    SketchSegment? trimBoundary;
    List<Point>? polyPoints;                 // незавершённая точка линии
    List<Point>? splinePoints;
    List<Point>? bezierPoints;
    Polyline? rubberLine;
    Rectangle? zonePreview;
    Point? zoneStart;
    Point? gateStart;
    Line? gatePreview;
    int arcPhase;
    Point arcCenter;
    double arcRadius, arcStartAngle;
    int ellipsePhase;
    Point ellCenter, ellAxis1;
    TextBox? diameterInput;
    bool suppressDiameterCommitClick;
    Shape? snapIndicator;
    System.Windows.Threading.DispatcherTimer? snapIndicatorTimer;
    SnapResult lastSnap;
    bool hasLastSnap;
    readonly Dictionary<Gate, Line> gateViews = new();

    FluidSolver? solver;
    WriteableBitmap? fieldBmp;
    Image? fieldImage;
    Image? vecLayer;                        // векторный оверлей (сглаженные стрелки WPF)
    readonly DrawingGroup vecDraw = new();
    bool running;
    volatile bool stepping;           // расчёт идёт в фоновом потоке, UI не блокируется
    int solverGen;                    // защита от устаревшего фонового шага при смене решателя
    readonly object stepGate = new(); // расчёт и смена границ — под одним замком (B3)
    string lastSavedJson = "";        // снимок последнего сохранённого/открытого эскиза
    string lastAutosavedJson = "";    // что уже ушло в автосохранение
    System.Windows.Threading.DispatcherTimer? autosaveTimer;
    bool closeConfirmed;
    string SketchJson() => JsonSerializer.Serialize(sketch, JsonOpt);

    // Режимы интерфейса (круг 14). Владелец режима — только UI-поток; фоновый расчёт его не меняет.
    public enum UiMode { Constructor, Calculation }
    UiMode uiMode = UiMode.Constructor;
    bool GeometryEditable => uiMode == UiMode.Constructor && !running;

    readonly Canvas nodeLayer = new() { IsHitTestVisible = false };
    string baseTitle = "";   // заголовок окна из XAML; режим дописывается к нему, сетка фона не трогается

    // Правка узлов (круг 19). Активная стенка/узел; перетаскивание не трогает решатель.
    LineSeg? activeLine; int activeNode = -1;
    LineSeg? dragLine; int dragIndex = -1;
    List<(LineSeg line, bool isStart)>? weldGroup;
    bool weldDragging;
    Point weldPrev;

    void ClearNodeEdit()
    {
        activeLine = null; activeNode = -1; dragLine = null; dragIndex = -1;
        weldGroup = null; weldDragging = false;
        splinePoints = null; bezierPoints = null;
        trimBoundary = null;
    }

    void NodeHint(string action)
    {
        if (activeLine is null)
        {
            Status.Foreground = Brushes.Orange;
            Status.Text = "Стенка не выбрана: W — перебор стенок, двойной клик по стенке — выбрать";
            return;
        }
        int li = sketch.Lines.IndexOf(activeLine) + 1;
        string act = activeNode >= 0 && activeNode < activeLine.Nodes.Count
            ? $"узел #{activeNode + 1} ({activeLine.Nodes[activeNode].X:F0};{activeLine.Nodes[activeNode].Y:F0})"
            : "узел не выбран";
        Status.Foreground = Brushes.LightGreen;
        Status.Text = $"Стенка {li}: узлов {activeLine.Nodes.Count}, {act} · {action}";
    }

    /// <summary>Геометрия изменена — прежние результаты недостоверны и убираются с экрана.
    /// Расчёт НЕ запускается: правка допустима только при остановленном расчёте.</summary>
    void InvalidateResults(string why)
    {
        running = false; StartBtn.Content = "▶ ПУСК";
        uiMode = UiMode.Constructor;
        solverGen++; stepping = false; solver = null; fieldBmp = null;
        if (fieldImage is not null) { Scene.Children.Remove(fieldImage); fieldImage = null; }
        vecDraw.Children.Clear();
        restartNote = "";
        UpdateContourChip();
        ApplyUiMode();
        Status.Foreground = Brushes.Orange;
        Status.Text = why + " — прежние результаты сброшены, нажмите ▶ ПУСК для расчёта на новой геометрии";
    }

    void BeginNodeDrag(LineSeg l, int idx)
    {
        activeLine = l; activeNode = idx; dragLine = l; dragIndex = idx;
        RebuildNodeLayer();
        NodeHint("ЛКМ — тянуть, ПКМ — удалить, Esc — снять");
    }

    void FinishNodeDrag()
    {
        if (dragLine is null) return;
        var l = dragLine;
        dragLine = null; dragIndex = -1;
        RebuildLineView(l); RebuildNodeLayer();
        InvalidateResults("Геометрия стенки изменена");
        NodeHint("нажмите ▶ ПУСК для расчёта на новой геометрии");
    }

    void BeginWeldDrag(double x, double y)
    {
        var g = NodeEdit.WeldGroup(sketch, x, y);
        if (g.Count == 0) return;
        weldGroup = g; weldDragging = true; weldPrev = new Point(x, y);
        activeLine = null; activeNode = -1; dragLine = null; dragIndex = -1;
        RebuildNodeLayer();
        Status.Foreground = Brushes.LightGreen;
        Status.Text = $"Стык: {g.Count} концов стенок двигаются разом · ЛКМ — тянуть, J — следующий стык, стрелки — двигать";
    }

    void FinishWeldDrag()
    {
        if (weldGroup is null) { weldDragging = false; return; }
        var g = weldGroup;
        weldDragging = false;
        foreach (var (l, _) in g) RebuildLineView(l);
        RebuildNodeLayer();
        InvalidateResults("Стык перемещён, контур замкнут");
    }

    void MoveActiveOrWeld(double dx, double dy)
    {
        if (weldGroup is not null)
        {
            if (!NodeEdit.TryMoveWeld(sketch, weldGroup, dx, dy))
            {
                weldGroup = null; weldDragging = false; RebuildNodeLayer();
                Status.Foreground = Brushes.Orange;
                Status.Text = "Стык не сдвинуть: он опирается на середину другой стенки — контур разомкнулся бы. Правьте промежуточные узлы";
                return;
            }
            foreach (var (l, _) in weldGroup) RebuildLineView(l);
            RebuildNodeLayer();
            InvalidateResults("Стык перемещён, контур замкнут");
            Status.Foreground = Brushes.LightGreen;
            Status.Text = $"Стык: {weldGroup.Count} концов · стрелки — двигать, J — следующий стык · нажмите ▶ ПУСК для расчёта";
            return;
        }
        MoveActiveNode(dx, dy);
    }

    void CycleWeld()
    {
        bool has = weldGroup is not null && weldGroup.Count > 0;
        double cx = 0, cy = 0;
        if (has)
        {
            var (l0, s0) = weldGroup![0];
            cx = s0 ? l0.X1 : l0.X2; cy = s0 ? l0.Y1 : l0.Y2;
        }
        var p = NodeEdit.NextJunction(sketch, cx, cy, has);
        if (double.IsNaN(p.x)) { Status.Foreground = Brushes.Orange; Status.Text = "Стенок нет"; return; }
        BeginWeldDrag(p.x, p.y);
        weldDragging = false;
    }

    void DeleteActiveNode()
    {
        var l = activeLine;
        if (l is null || !NodeEdit.CanDeleteNode(l, activeNode))
        { NodeHint("промежуточный узел не выбран"); return; }
        NodeEdit.Remove(l, activeNode);
        activeNode = -1; dragLine = null; dragIndex = -1;
        RebuildLineView(l); RebuildNodeLayer();
        InvalidateResults("Узел удалён, стенка спрямлена");
        NodeHint("результаты сброшены · нажмите ▶ ПУСК");
    }

    void CycleWall()
    {
        var next = NodeEdit.NextWall(sketch, activeLine);
        if (next is null) { Status.Foreground = Brushes.Orange; Status.Text = "Стенок нет"; return; }
        activeLine = next;
        activeNode = activeLine.Nodes.Count > 0 ? 0 : -1;
        RebuildNodeLayer();
        NodeHint("Insert — новый узел, Tab — следующий узел, стрелки — двигать");
    }

    void CycleNode()
    {
        var l = activeLine;
        if (l is null) { CycleWall(); return; }
        if (l.Nodes.Count == 0)
        { NodeHint("узлов нет — Insert создаёт узел в середине длинного отрезка"); return; }
        activeNode = NodeEdit.NextNode(l, activeNode);
        RebuildNodeLayer();
        NodeHint("стрелки — двигать, Delete — удалить");
    }

    void InsertNodeByKey()
    {
        var l = activeLine;
        if (l is null) { CycleWall(); l = activeLine; }
        if (l is null) return;
        activeNode = NodeEdit.InsertMid(l);
        RebuildLineView(l); RebuildNodeLayer();
        InvalidateResults("Узел добавлен");
        NodeHint("результаты сброшены · стрелки — двигать, Delete — удалить");
    }

    void MoveActiveNode(double dx, double dy)
    {
        var l = activeLine;
        if (l is null || !NodeEdit.Move(l, activeNode, dx, dy))
        { NodeHint("узел не выбран — Tab выбирает узел"); return; }
        RebuildLineView(l); RebuildNodeLayer();
        InvalidateResults("Узел перемещён");
        NodeHint("результаты сброшены · стрелки — двигать, Delete — удалить");
    }

    void HideCursorGuides()
    {
        CrossH.Visibility = CrossV.Visibility = Visibility.Collapsed;
        CoordTip.Visibility = Visibility.Collapsed;
        if (rubberLine is not null) rubberLine.Visibility = Visibility.Collapsed;
        if (zonePreview is not null) zonePreview.Visibility = Visibility.Collapsed;
        if (gatePreview is not null) gatePreview.Visibility = Visibility.Collapsed;
    }

    /// <summary>Единственный писатель вида режима. Режим не пишется в Status — его затирает
    /// сообщение о стационарном состоянии (урок B8).</summary>
    void ApplyUiMode()
    {
        bool ctor = uiMode == UiMode.Constructor;
        ModeBadge.Text = ctor ? "◌ КОНСТРУКТОР · правка разрешена" : "● РАСЧЁТ · правка запрещена";
        ModeBadge.Foreground = new SolidColorBrush(ctor ? Color.FromRgb(0xFF, 0xD4, 0x79) : Color.FromRgb(0x7C, 0xEF, 0xA8));
        ModeBadgeBg.Background = new SolidColorBrush(ctor ? Color.FromRgb(0x4A, 0x3A, 0x1A) : Color.FromRgb(0x1B, 0x4A, 0x2E));
        // Сетка фона (DrawingBrush в XAML) не затирается: режим виден в заголовке окна и бейдже.
        Title = baseTitle + (ctor ? " — КОНСТРУКТОР" : " — РАСЧЁТ");
        nodeLayer.Visibility = ctor ? Visibility.Visible : Visibility.Collapsed;
        ToolPanel.Visibility = ctor ? Visibility.Visible : Visibility.Collapsed;
        RebuildNodeLayer();
    }

    /// <summary>Узлы и подписи стенок. Концы линии — узлы соединения (квадрат),
    /// промежуточные узлы — круг. Подотрезки одной стены НЕ выделяются.</summary>
    void RebuildNodeLayer()
    {
        nodeLayer.Children.Clear();
        if (uiMode != UiMode.Constructor) return;
        double s = 1.0 / Math.Max(0.05, zoom);
        var junc = new SolidColorBrush(Color.FromRgb(0xFF, 0xD4, 0x79));
        var mid = new SolidColorBrush(Color.FromRgb(0x7C, 0xEF, 0xA8));
        foreach (var l in sketch.Lines)
        {
            AddHandle(l.X1, l.Y1, 7 * s, junc, true);
            AddHandle(l.X2, l.Y2, 7 * s, junc, true);
            foreach (var n in l.Nodes) AddHandle(n.X, n.Y, 5 * s, mid, false);
            var pts = l.Chain();
            int m = pts.Length / 2;
            double lx = 0.5 * (pts[m - 1].X + pts[m].X), ly = 0.5 * (pts[m - 1].Y + pts[m].Y);
            string cap = string.IsNullOrWhiteSpace(l.Name) ? $"h={l.HWall:0.###} T={l.TWall:0.##}" : l.Name;
            var tb = new TextBlock
            {
                Text = cap, FontSize = 10 * s, Foreground = Brushes.White,
                Background = new SolidColorBrush(Color.FromArgb(190, 0x10, 0x13, 0x1A)),
                Padding = new Thickness(3 * s, 1 * s, 3 * s, 1 * s)
            };
            Canvas.SetLeft(tb, lx + 6 * s); Canvas.SetTop(tb, ly + 6 * s);
            nodeLayer.Children.Add(tb);
        }
    }

    void AddHandle(double x, double y, double size, Brush fill, bool square)
    {
        Shape sh = square
            ? new Rectangle { Width = size, Height = size, Fill = fill, Stroke = Brushes.Black, StrokeThickness = 0.6 }
            : new Ellipse { Width = size, Height = size, Fill = fill, Stroke = Brushes.Black, StrokeThickness = 0.6 };
        Canvas.SetLeft(sh, x - size / 2); Canvas.SetTop(sh, y - size / 2);
        nodeLayer.Children.Add(sh);
    }
    System.Windows.Threading.DispatcherTimer? cellRestartTimer;   // задержка: слайдер шлёт событие на каждое деление
    string restartNote = "";   // B8: постоянный маркер перезапуска, живёт до СТОП/открытия эскиза

    /// <summary>Смена размера ячейки — это ДРУГАЯ сетка. Расчёт начинается заново, время обнуляется.</summary>
    void RestartWithNewCell()
    {
        if (solver is null || !running) return;
        int newCell = (int)CellSize.Value;
        if (newCell == solver.Cell) return;
        running = false;
        uiMode = UiMode.Constructor;
        StartStop_Click(StartBtn, new RoutedEventArgs());   // полный СТОП → ПУСК: новый решатель, SimTime = 0
        if (running && solver is not null)
        {
            restartNote = $"ЗАНОВО с t=0 · ячейка {newCell} px";
            Status.Foreground = Brushes.Orange;
            Status.Text = $"Расчёт НАЧАТ ЗАНОВО: сетка {solver.W}×{solver.H}, ячейка {newCell} px · время обнулено, прежние результаты сброшены";
        }
        ApplyUiMode();
    }
    bool EnterConstructorIfAllowed()
    {
        if (GeometryEditable) return true;
        Status.Foreground = Brushes.Orange;
        Status.Text = "Режим расчёта: нажмите ■ СТОП, чтобы править геометрию";
        return false;
    }
    const double DT = 0.004;   // модельных секунд на кадр (внутри — устойчивые подшаги по CFL)
    double timeScale = 1.0;    // замедление/ускорение времени: модельных секунд на кадр = DT * timeScale
    int SS = 3;                             // суперсэмплинг: пикселей битмапа на ячейку (адаптивный)
    double lastVmax = 1;                    // последняя нормировка скорости (для длины стрелок)
    bool steady;                            // стационарное состояние достигнуто
    double prevSumU = -1;
    int steadyFrames;
    double fVmax = 1, fPmin = 0, fPspan = 1, fCmax = 1, fTmin = 20, fTspan = 1;   // зафиксированная нормировка

    enum ViewMode { Speed, Pressure, Component, Temperature }
    ViewMode mode = ViewMode.Speed;
    int compSel;                                    // 0 = A, 1 = B
    readonly List<float> histU = new(), histP = new();
    int frame;

    double zoom = 1.0, panX = 0, panY = 0;
    const double SnapStep = 10;
    Point prevScreen;

    static readonly JsonSerializerOptions JsonOpt = new() { IncludeFields = true, WriteIndented = true };

    public MainWindow()
    {
        InitializeComponent();
        View.Focus();
        ApplyTransform();
        CompositionTarget.Rendering += OnFrame;
        CellSize.ValueChanged += (_, _) =>
        {
            CellSizeLab.Text = $"Ячейка сетки: {(int)CellSize.Value} px";
            if (!running || solver is null) return;
            if ((int)CellSize.Value == solver.Cell) return;
            Status.Foreground = Brushes.Orange;
            Status.Text = "Размер ячейки изменён — расчёт будет начат заново…";
            if (cellRestartTimer is null)
            {
                cellRestartTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
                cellRestartTimer.Tick += (_, _) => { cellRestartTimer!.Stop(); RestartWithNewCell(); };
            }
            cellRestartTimer.Stop();
            cellRestartTimer.Start();
        };
        foreach (var r in RoughItems) RoughBox.Items.Add($"{r.name} — ε = {r.mm.ToString("0.####", CultureInfo.InvariantCulture)} мм");
        RoughBox.SelectedIndex = 2;                       // сталь новая, 0,045 мм
        UpdateContourChip();
        Canvas.SetZIndex(nodeLayer, 6);
        Scene.Children.Add(nodeLayer);
        baseTitle = Title;
        View.ClipToBounds = true;                       // содержимое не выходит за канву
        View.MouseLeave += (_, _) => HideCursorGuides(); // курсор ушёл на другой монитор — превью не следуют
        ApplyUiMode();
        lastSavedJson = SketchJson();
        StartAutosave();
        Loaded += MainWindow_Loaded;
    }

    void ApplyTransform()
    {
        var g = new TransformGroup();
        g.Children.Add(new ScaleTransform(zoom, zoom));
        g.Children.Add(new TranslateTransform(panX, panY));
        Scene.RenderTransform = g;
        ZoomBar.Text = $"   Масштаб: {zoom * 100:F0}%";
        RebuildNodeLayer();
    }

    SnapMask CurrentSnapMask => tool switch
    {
        Tool.Line or Tool.Polyline or Tool.Rect or Tool.Circle or Tool.Arc or Tool.Ellipse or Tool.Snap
            when SnapOn.IsChecked == true => SnapMask.End | SnapMask.Mid | SnapMask.Center | SnapMask.Intersection | SnapMask.Grid,
        _ => SnapMask.None
    };

    Point ScreenToWorld(Point p)
    {
        double x = (p.X - panX) / zoom, y = (p.Y - panY) / zoom;
        var mask = CurrentSnapMask;
        if (mask != SnapMask.None)
        {
            var snap = sketch.SnapTo(x, y, zoom, mask, gridStep: SnapStep);
            lastSnap = snap;
            hasLastSnap = snap.Found;
            if (snap.Found) { x = snap.X; y = snap.Y; }
        }
        else hasLastSnap = false;
        return new Point(x, y);
    }

    void ShowSnapIndicator()
    {
        if (!hasLastSnap) return;
        if (snapIndicator is null)
        {
            snapIndicator = new Ellipse
            {
                Width = 8 / zoom, Height = 8 / zoom,
                Stroke = Brushes.Gold, StrokeThickness = 1.5 / zoom,
                Fill = Brushes.Transparent, IsHitTestVisible = false
            };
            Canvas.SetZIndex(snapIndicator, 9);
            Scene.Children.Add(snapIndicator);
        }
        snapIndicator.Width = snapIndicator.Height = 8 / zoom;
        snapIndicator.StrokeThickness = 1.5 / zoom;
        Canvas.SetLeft(snapIndicator, lastSnap.X - 4 / zoom);
        Canvas.SetTop(snapIndicator, lastSnap.Y - 4 / zoom);
        snapIndicator.Visibility = Visibility.Visible;
        snapIndicatorTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        snapIndicatorTimer.Stop();
        snapIndicatorTimer.Tick -= SnapIndicatorTimer_Tick;
        snapIndicatorTimer.Tick += SnapIndicatorTimer_Tick;
        snapIndicatorTimer.Start();
    }

    void SnapIndicatorTimer_Tick(object? sender, EventArgs e)
    {
        snapIndicatorTimer?.Stop();
        if (snapIndicator is not null) snapIndicator.Visibility = Visibility.Hidden;
    }

    // ---------- Чипы ----------

    void Tool_Click(object sender, RoutedEventArgs e)
    {
        if (!EnterConstructorIfAllowed()) return;
        if (sender is ToggleButton tb && tb.Tag is string tag)
        {
            tool = tag switch
            {
                "Line" => Tool.Line, "Polyline" => Tool.Polyline, "Rect" => Tool.Rect,
                "Circle" => Tool.Circle, "Arc" => Tool.Arc, "Ellipse" => Tool.Ellipse,
                "Spline" => Tool.Spline, "Bezier" => Tool.Bezier,
                "Snap" => Tool.Snap, "Trim" => Tool.Trim, "Eraser" => Tool.Eraser,
                _ => tool
            };
            if (tool == Tool.Snap) SnapOn.IsChecked = true;
            foreach (var btn in new[] { BtnLine, BtnPolyline, BtnRect, BtnCircle, BtnArc, BtnEllipse, BtnSnap, BtnTrim, BtnEraser })
                if (btn is not null && btn != tb) btn.IsChecked = false;
            Status.Foreground = Brushes.LightGreen;
            Status.Text = $"Инструмент: {tag}";
        }
        else
        {
            tool = sender switch
            {
                _ when sender == ToolPort => Tool.Port,
                _ when sender == ToolGate => Tool.Gate,
                _ when sender == ToolEraser => Tool.Eraser,
                _ => Tool.Line,
            };
        }
        ToolLine.IsChecked = tool == Tool.Line;
        ToolPort.IsChecked = tool == Tool.Port;
        ToolGate.IsChecked = tool == Tool.Gate;
        ToolEraser.IsChecked = tool == Tool.Eraser;
        if (BtnLine is not null) BtnLine.IsChecked = tool == Tool.Line;
        if (BtnPolyline is not null) BtnPolyline.IsChecked = tool == Tool.Polyline;
        if (BtnRect is not null) BtnRect.IsChecked = tool == Tool.Rect;
        if (BtnCircle is not null) BtnCircle.IsChecked = tool == Tool.Circle;
        if (BtnArc is not null) BtnArc.IsChecked = tool == Tool.Arc;
        if (BtnEllipse is not null) BtnEllipse.IsChecked = tool == Tool.Ellipse;
        if (BtnSnap is not null) BtnSnap.IsChecked = tool == Tool.Snap;
        if (BtnTrim is not null) BtnTrim.IsChecked = tool == Tool.Trim;
        if (BtnEraser is not null) BtnEraser.IsChecked = tool == Tool.Eraser;
        pending = null; polyPoints = null; splinePoints = null; bezierPoints = null; arcPhase = ellipsePhase = 0;
        if (diameterInput is not null) { View.Children.Remove(diameterInput); diameterInput = null; }
        if (rubberLine is not null) { Scene.Children.Remove(rubberLine); rubberLine = null; }
    }

    void PScaleFull_Click(object s, RoutedEventArgs e)
    {
        PMinBox.Text = "-1"; PMaxBox.Text = "500";
        PScaleAuto.IsChecked = false;
        ModePressure.IsChecked = true; ModeSpeed.IsChecked = false;
        ModeComp.IsChecked = false; ModeTemp.IsChecked = false;
        mode = ViewMode.Pressure;
        LegendMin.Text = "-1.0000"; LegendMax.Text = "500.0000";
    }

    void Mode_Click(object sender, RoutedEventArgs e)
    {
        mode = sender switch
        {
            _ when sender == ModePressure => ViewMode.Pressure,
            _ when sender == ModeComp => ViewMode.Component,
            _ when sender == ModeTemp => ViewMode.Temperature,
            _ => ViewMode.Speed,
        };
        ModeSpeed.IsChecked = mode == ViewMode.Speed;
        ModePressure.IsChecked = mode == ViewMode.Pressure;
        ModeComp.IsChecked = mode == ViewMode.Component;
        ModeTemp.IsChecked = mode == ViewMode.Temperature;
    }

    void CompSel_Changed(object s, SelectionChangedEventArgs e)
    {
        if (CompSelBox is not null && CompSelBox.SelectedIndex >= 0) compSel = CompSelBox.SelectedIndex;
    }

    /// <summary>Слайдер замедления/ускорения времени: 0…100 → 0.01×…3.16× (логарифмическая шкала).</summary>
    void TimeScale_Changed(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TimeScale is null) return;
        timeScale = Math.Pow(10, -2 + 2.5 * TimeScale.Value / 100.0);
        if (TimeLab is not null) TimeLab.Text = $"Скорость времени: ×{timeScale:F2}";
    }

    // ---------- Редактирование ----------

    void Field_LeftDown(object sender, MouseButtonEventArgs e)
    {
        if (!EnterConstructorIfAllowed()) return;
        if (suppressDiameterCommitClick) { suppressDiameterCommitClick = false; return; }
        if (diameterInput is not null)
        {
            bool hasDiameter = !string.IsNullOrWhiteSpace(diameterInput.Text);
            if (hasDiameter) { CompleteDiameterInput(); return; }
            View.Children.Remove(diameterInput);
            diameterInput = null;
        }
        var screen = e.GetPosition(View);
        var world = ScreenToWorld(screen);
        if (hasLastSnap && CurrentSnapMask != SnapMask.None) ShowSnapIndicator();

        // Double-click and node editing (round 19).
        var wpick = sketch.PickAt(world.X, world.Y, zoom);
        if (e.ClickCount == 2)
        {
            pending = null;
            if (rubberLine is not null) { Scene.Children.Remove(rubberLine); rubberLine = null; }
            if (wpick.Kind == PickKind.Node) { BeginNodeDrag(wpick.Line!, wpick.Index); return; }
            if (wpick.Kind == PickKind.Wall)
            {
                activeLine = wpick.Line!;
                activeNode = activeLine.Nodes.Count > 0 ? 0 : -1;
                RebuildNodeLayer();
                NodeHint("ЛКМ по отрезку — новый узел, Insert — узел в середине, Esc — снять правку");
                return;
            }
            if (wpick.Kind == PickKind.Junction)
            {
                // The model rolls back a junction move if it would open the contour.
                BeginWeldDrag(world.X, world.Y);
                return;
            }
            if (tool != Tool.Spline) ClearNodeEdit();
            RebuildNodeLayer();
            return;
        }
        if (weldGroup is not null)
        {
            if (wpick.Kind == PickKind.Junction) { BeginWeldDrag(world.X, world.Y); return; }
            weldGroup = null; weldDragging = false; RebuildNodeLayer();
            Status.Foreground = Brushes.Orange;
            Status.Text = "Правка стыка снята — клик был вне стыка";
            return;
        }
        if (activeLine is not null)
        {
            if (wpick.Kind == PickKind.Node && ReferenceEquals(wpick.Line, activeLine))
            { BeginNodeDrag(activeLine, wpick.Index); return; }
            if (wpick.Kind == PickKind.Wall && ReferenceEquals(wpick.Line, activeLine))
            {
                int idx = NodeEdit.InsertAt(activeLine, world.X, world.Y, zoom);
                if (idx >= 0)
                {
                    RebuildLineView(activeLine);
                    BeginNodeDrag(activeLine, idx);
                    InvalidateResults("Узел добавлен");
                    NodeHint("результаты сброшены · ЛКМ — тянуть, Esc — снять");
                    return;
                }
            }
            ClearNodeEdit(); RebuildNodeLayer();
            Status.Foreground = Brushes.Orange;
            Status.Text = "Правка узлов снята — клик был вне выбранной стенки";
            return;
        }

        if (tool == Tool.Eraser)
        {
            EraseAt(world);
            return;
        }
        if (tool == Tool.Line)
        {
            if (OrthoOn.IsChecked == true && pending is { } pp)
            {
                if (Math.Abs(world.X - pp.X) > Math.Abs(world.Y - pp.Y)) world.Y = pp.Y; else world.X = pp.X;
            }
            if (pending is { } p0)
            {
                AddLine(new LineSeg(p0.X, p0.Y, world.X, world.Y));
                pending = world;
            }
            else pending = world;
        }
        else if (tool == Tool.Polyline)
        {
            if (pending is { } p0)
            {
                polyPoints ??= new List<Point>();
                polyPoints.Add(world);
                rubberLine ??= AddRubber();
                var pc = new PointCollection { p0 };
                foreach (var pp in polyPoints) pc.Add(pp);
                pc.Add(world);
                rubberLine.Points = pc;
            }
            else { pending = world; polyPoints = new List<Point>(); }
        }
        else if (tool == Tool.Rect)
        {
            if (pending is { } p0)
            {
                double rx = Math.Min(p0.X, world.X), ry = Math.Min(p0.Y, world.Y);
                double rw = Math.Abs(world.X - p0.X), rh = Math.Abs(world.Y - p0.Y);
                if (rw > 1 && rh > 1)
                {
                    AddSegment(new RectSegment { X = rx, Y = ry, W = rw, H = rh });
                    pending = null;
                }
            }
            else pending = world;
        }
        else if (tool == Tool.Circle)
        {
            if (pending is { } center)
            {
                if (diameterInput is not null)
                {
                    if (!string.IsNullOrWhiteSpace(diameterInput.Text))
                    {
                        CompleteDiameterInput();
                        return;
                    }
                    // The second click is the legacy radius gesture when no diameter was entered.
                    View.Children.Remove(diameterInput);
                    diameterInput = null;
                }
                double r = Math.Sqrt((world.X-center.X)*(world.X-center.X)+(world.Y-center.Y)*(world.Y-center.Y));
                if (r > 1)
                {
                    AddSegment(new CircleSegment { CX = center.X, CY = center.Y, Radius = r });
                    pending = null;
                }
            }
            else
            {
                pending = world;
                var inputPosition = screen;
                diameterInput = new TextBox
                {
                    Width = 74, Height = 26, Text = "", FontSize = 13,
                    Background = Brushes.White, Foreground = Brushes.Black,
                    BorderBrush = Brushes.DodgerBlue, BorderThickness = new Thickness(1),
                    ToolTip = "Введите диаметр и нажмите Enter"
                };
                Canvas.SetLeft(diameterInput, inputPosition.X);
                Canvas.SetTop(diameterInput, inputPosition.Y);
                View.Children.Add(diameterInput);
                diameterInput.KeyDown += DiameterInput_KeyDown;
                diameterInput.LostFocus += DiameterInput_LostFocus;
                diameterInput.Focus();
                diameterInput.SelectAll();
            }
        }
        else if (tool == Tool.Spline)
        {
            // Collect spline control points; a double-click or Enter completes the spline.
            splinePoints ??= new List<Point>();
            splinePoints.Add(world);
            if (rubberLine is not null) Scene.Children.Remove(rubberLine);
            rubberLine = AddRubber();
            var pc = new PointCollection();
            foreach (var p in splinePoints) pc.Add(p);
            rubberLine.Points = pc;
            Status.Foreground = Brushes.LightGreen;
            Status.Text = $"Сплайн: {splinePoints.Count} точек · двойной клик или Enter — завершить";
        }
        else if (tool == Tool.Bezier)
        {
            bezierPoints ??= new List<Point>();
            bezierPoints.Add(world);
            if (bezierPoints.Count == 4)
            {
                var seg = new SFDB_1.Fluid.BezierSegment
                {
                    P0 = (bezierPoints[0].X, bezierPoints[0].Y),
                    P1 = (bezierPoints[1].X, bezierPoints[1].Y),
                    P2 = (bezierPoints[2].X, bezierPoints[2].Y),
                    P3 = (bezierPoints[3].X, bezierPoints[3].Y)
                };
                AddSegment(seg);
                bezierPoints.Clear();
                Status.Foreground = Brushes.LightGreen;
                Status.Text = "Кривая Безье добавлена (4 контрольные точки)";
            }
            else
            {
                Status.Foreground = Brushes.LightGreen;
                Status.Text = $"Безье: точка {bezierPoints.Count}/4 · кликните ещё {4 - bezierPoints.Count}";
            }
        }
        else if (tool == Tool.Arc)
        {
            if (arcPhase == 0)
            {
                arcCenter = world;
                arcPhase = 1;
            }
            else if (arcPhase == 1)
            {
                arcRadius = Math.Sqrt((world.X - arcCenter.X) * (world.X - arcCenter.X)
                                    + (world.Y - arcCenter.Y) * (world.Y - arcCenter.Y));
                if (arcRadius > 1)
                {
                    arcStartAngle = Math.Atan2(world.Y - arcCenter.Y, world.X - arcCenter.X);
                    arcPhase = 2;
                }
            }
            else
            {
                double endAngle = Math.Atan2(world.Y - arcCenter.Y, world.X - arcCenter.X);
                if (Math.Abs(endAngle - arcStartAngle) > 1e-6)
                    AddSegment(new SFDB_1.Fluid.ArcSegment { CX = arcCenter.X, CY = arcCenter.Y, Radius = arcRadius,
                        StartAngle = arcStartAngle, EndAngle = endAngle });
                arcPhase = 0;
                if (rubberLine is not null) { Scene.Children.Remove(rubberLine); rubberLine = null; }
            }
        }
        else if (tool == Tool.Ellipse)
        {
            if (ellipsePhase == 0)
            {
                ellCenter = world;
                ellipsePhase = 1;
            }
            else if (ellipsePhase == 1)
            {
                ellAxis1 = world;
                if (Math.Sqrt((world.X - ellCenter.X) * (world.X - ellCenter.X)
                            + (world.Y - ellCenter.Y) * (world.Y - ellCenter.Y)) > 1)
                    ellipsePhase = 2;
            }
            else
            {
                double dx = ellAxis1.X - ellCenter.X, dy = ellAxis1.Y - ellCenter.Y;
                double a = Math.Sqrt(dx * dx + dy * dy);
                double rotation = Math.Atan2(dy, dx);
                double b = Math.Abs(-(world.X - ellCenter.X) * Math.Sin(rotation)
                                     + (world.Y - ellCenter.Y) * Math.Cos(rotation));
                if (a > 1 && b > 1)
                    AddSegment(new EllipseSegment { CX = ellCenter.X, CY = ellCenter.Y, A = a, B = b, Rotation = rotation });
                ellipsePhase = 0;
                if (rubberLine is not null) { Scene.Children.Remove(rubberLine); rubberLine = null; }
            }
        }
        else if (tool == Tool.Snap)
        {
            ShowSnapIndicator();
        }
        else if (tool == Tool.Trim)
        {
            SketchSegment? bestSegment = null; double bestDistance = 9 / Math.Max(0.05, zoom);
            foreach (var candidate in sketch.Segments)
            {
                var points = candidate.Chain();
                for (int i = 0; i + 1 < points.Length; i++)
                {
                    double dx = points[i + 1].X - points[i].X, dy = points[i + 1].Y - points[i].Y;
                    double len2 = dx * dx + dy * dy;
                    double t = len2 < 1e-9 ? 0 : Math.Clamp(((world.X - points[i].X) * dx + (world.Y - points[i].Y) * dy) / len2, 0, 1);
                    double qx = points[i].X + t * dx - world.X, qy = points[i].Y + t * dy - world.Y;
                    double distance = Math.Sqrt(qx * qx + qy * qy);
                    if (distance < bestDistance) { bestDistance = distance; bestSegment = candidate; }
                }
            }

            if (trimBoundary is null)
            {
                if (bestSegment is null)
                {
                    Status.Foreground = Brushes.Orange;
                    Status.Text = "Trim не выполнен: пересечение не найдено";
                    return;
                }
                trimBoundary = bestSegment;
                Status.Foreground = Brushes.LightGreen;
                Status.Text = "Граница Trim выбрана; кликните по обрезаемому сегменту";
                return;
            }

            if (bestSegment is null)
            {
                Status.Foreground = Brushes.Orange;
                Status.Text = "Trim не выполнен: пересечение не найдено";
                return;
            }

            int targetIndex = sketch.Segments.IndexOf(bestSegment);
            if (targetIndex >= 0 && sketch.Trim(trimBoundary, bestSegment, world.X, world.Y))
            {
                if (segmentViews.Remove(bestSegment, out var oldView)) Scene.Children.Remove(oldView);
                SketchSegment trimmedSegment = sketch.Segments[targetIndex];
                segmentViews[trimmedSegment] = MakeSegmentView(trimmedSegment);
                trimBoundary = null;
                InvalidateResults("Геометрия изменена");
                Status.Foreground = Brushes.LightGreen;
                Status.Text = "Сегмент обрезан";
            }
            else
            {
                Status.Foreground = Brushes.Orange;
                Status.Text = "Trim не выполнен: пересечение не найдено";
            }
        }
        else if (tool == Tool.Gate) // Арматура: тянем отрезок вдоль стенки канала
        {
            gateStart = world;
            gatePreview = new Line
            {
                X1 = world.X, Y1 = world.Y, X2 = world.X, Y2 = world.Y,
                Stroke = Brushes.Orange, StrokeThickness = 3,
                StrokeDashArray = new DoubleCollection { 3, 3 },
            };
            Canvas.SetZIndex(gatePreview, 4);
            Scene.Children.Add(gatePreview);
        }
        else // Port: тянем прямоугольник порта (краевого условия)
        {
            zoneStart = world;
            zonePreview = new Rectangle
            {
                Stroke = Brushes.LightGreen,
                StrokeThickness = 1.2, StrokeDashArray = new DoubleCollection { 4, 3 },
                Fill = new SolidColorBrush(Color.FromArgb(40, 80, 220, 120))
            };
            Canvas.SetZIndex(zonePreview, 3);
            Scene.Children.Add(zonePreview);
        }
    }

    void DiameterInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        CompleteDiameterInput();
    }

    void DiameterInput_LostFocus(object sender, RoutedEventArgs e)
    {
        bool hadInput = !string.IsNullOrWhiteSpace(diameterInput?.Text);
        CompleteDiameterInput();
        suppressDiameterCommitClick = hadInput;
    }

    void CompleteDiameterInput()
    {
        var input = diameterInput;
        if (input is null) return;
        diameterInput = null;
        input.KeyDown -= DiameterInput_KeyDown;
        input.LostFocus -= DiameterInput_LostFocus;
        View.Children.Remove(input);

        // Leaving an empty field is the gesture that permits the legacy second-click radius path.
        if (!double.TryParse(input.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double diameter)
            && !double.TryParse(input.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out diameter))
            return;
        if (pending is not { } center || diameter <= 0 || !double.IsFinite(diameter))
        {
            pending = null;
            Status.Foreground = Brushes.Orange;
            Status.Text = "Диаметр должен быть положительным числом";
            return;
        }
        AddSegment(new CircleSegment { CX = center.X, CY = center.Y, Radius = diameter / 2 });
        pending = null;
    }

    Polyline MakeLineView(LineSeg l)
    {
        var view = new Polyline
        {
            Stroke = Brushes.White,
            StrokeThickness = 1.6 / zoom,
            Points = ToPoints(l)
        };
        Canvas.SetZIndex(view, 2);
        Scene.Children.Add(view);
        return view;
    }

    static PointCollection ToPoints(LineSeg l)
    {
        var pc = new PointCollection();
        foreach (var p in l.Chain()) pc.Add(new Point(p.X, p.Y));
        return pc;
    }

    /// <summary>Перерисовать стену после изменения её узлов (одна полилиния, без подотрезков).</summary>
    void RebuildLineView(LineSeg l)
    {
        if (lineViews.TryGetValue(l, out var old)) Scene.Children.Remove(old);
        lineViews[l] = MakeLineView(l);
    }

    void AddLine(LineSeg l)
    {
        lineViews[l] = MakeLineView(l);
        sketch.Lines.Add(l);
        // Keep the legacy calculation model and polymorphic drawing/trim model in sync.
        var seg = new SFDB_1.Fluid.LineSegment(l.X1, l.Y1, l.X2, l.Y2)
            { HWall = l.HWall, TWall = l.TWall, Name = l.Name ?? "" };
        foreach (var n in l.Nodes) seg.Nodes.Add(new WallNode(n.X, n.Y));
        sketch.Segments.Add(seg);
        seg.LegacyRef = l;
        segmentViews[seg] = MakeSegmentView(seg);
        UpdateContourChip();
    }

    void AddSegment(SketchSegment seg)
    {
        sketch.Segments.Add(seg);
        segmentViews[seg] = MakeSegmentView(seg);
        UpdateContourChip();
    }

    Shape MakeSegmentView(SketchSegment seg)
    {
        var view = new Polyline
        {
            Points = new PointCollection(),
            Stroke = Brushes.White, StrokeThickness = 1.6 / zoom
        };
        foreach (var p in seg.Chain()) ((Polyline)view).Points.Add(new Point(p.X, p.Y));
        Canvas.SetZIndex(view, 2);
        Scene.Children.Add(view);
        return view;
    }

    /// <summary>Ластик: удаляет ближайшую стенку (по расстоянию до отрезка) или зону под курсором.</summary>
    void EraseAt(Point w)
    {
        // арматура и зоны — поверх стенок
        {
            Gate? gBest = null; double gD = Math.Max(6, 10 / zoom);
            foreach (var gt in sketch.Gates)
                if (DistToSeg(w, new LineSeg(gt.X1, gt.Y1, gt.X2, gt.Y2)) is var d && d < gD) { gD = d; gBest = gt; }
            if (gBest is not null) { RemoveGate(gBest); return; }
        }
        foreach (var z in sketch.Zones.ToArray())
        {
            double x0 = Math.Min(z.X1, z.X2), x1 = Math.Max(z.X1, z.X2);
            double y0 = Math.Min(z.Y1, z.Y2), y1 = Math.Max(z.Y1, z.Y2);
            if (w.X >= x0 && w.X <= x1 && w.Y >= y0 && w.Y <= y1)
            {
                RemoveZone(z); return;
            }
        }
        double tol = Math.Max(6, 10 / zoom);
        LineSeg? best = null; double bestD = tol;
        foreach (var l in sketch.Lines)
        {
            double d = DistToSeg(w, l);
            if (d < bestD) { bestD = d; best = l; }
        }
        if (best is not null) RemoveLine(best);
    }

    static double DistToSeg(Point p, LineSeg l)
    {
        var pts = l.Chain();
        double best = double.MaxValue;
        for (int i = 0; i + 1 < pts.Length; i++)
        {
            double dx = pts[i + 1].X - pts[i].X, dy = pts[i + 1].Y - pts[i].Y;
            double len2 = dx * dx + dy * dy;
            double t = len2 > 1e-9 ? Math.Clamp(((p.X - pts[i].X) * dx + (p.Y - pts[i].Y) * dy) / len2, 0, 1) : 0;
            double qx = pts[i].X + t * dx, qy = pts[i].Y + t * dy;
            best = Math.Min(best, Math.Sqrt((p.X - qx) * (p.X - qx) + (p.Y - qy) * (p.Y - qy)));
        }
        return best;
    }

    void RemoveLine(LineSeg l)
    {
        if (lineViews.Remove(l, out var v)) Scene.Children.Remove(v);
        sketch.Lines.Remove(l);
        UpdateContourChip();
        Status.Text = $"Стерта стенка (линий: {sketch.Lines.Count})";
    }

    void RemoveZone(FlowZone z)
    {
        if (zoneViews.Remove(z, out var r)) Scene.Children.Remove(r);
        sketch.Zones.Remove(z);
        UpdateContourChip();
        Status.Text = "Стерт порт";
    }

    Rectangle MakeZoneView(FlowZone z)
    {
        var r = new Rectangle
        {
            Stroke = Brushes.LightGreen,
            StrokeThickness = 1.2,
            Fill = new SolidColorBrush(Color.FromArgb(40, 80, 220, 120)),
            Cursor = Cursors.Hand,
        };
        r.MouseRightButtonDown += (o, ev) =>
        {
            ev.Handled = true;
            if (tool == Tool.Eraser) RemoveZone(z); else EditZone(z);
        };
        double x = Math.Min(z.X1, z.X2), y = Math.Min(z.Y1, z.Y2);
        r.Width = Math.Abs(z.X2 - z.X1); r.Height = Math.Abs(z.Y2 - z.Y1);
        Canvas.SetLeft(r, x); Canvas.SetTop(r, y);
        Canvas.SetZIndex(r, 1);
        Scene.Children.Add(r);
        UpdateZoneTip(z, r);
        return r;
    }

    /// <summary>Редактирование точки ввода/вывода: ПКМ по её прямоугольнику.</summary>
    void EditZone(FlowZone z)
    {
        if (!EnterConstructorIfAllowed()) return;
        var dlg = new ZoneEditor(z, sketch) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            UpdateZoneTip(z);
            RefreshPortList();
            if (solver is not null)
            {
                lock (stepGate)   // B3: параметры порта меняются между шагами, не во время шага
                {
                    int zi = sketch.Zones.IndexOf(z);
                    if (zi >= 0 && zi < solver.ZoneSpecs.Count)
                    {
                        var spec = solver.ZoneSpecs[zi];
                        spec.P = z.Pressure;
                        spec.T = z.Temperature;
                        spec.Comp = z.Comp;
                    }
                }
            }
            Status.Text = ""; Status.Foreground = Brushes.LightGreen;
            Status.Text = $"Порт: P = {Components.KPaToAti(z.Pressure):F4} ати, T = {z.Temperature:F1} °C, состав: {z.Comp}";
        }
    }

    void UpdateZoneTip(FlowZone z, Rectangle? r = null)
    {
        r ??= zoneViews.GetValueOrDefault(z);
        if (r is null) return;
        r.ToolTip = $"Порт{(!z.IsOpen ? " (закрыт)" : "")}: P = {Components.KPaToAti(z.Pressure):F4} ати"
                  + $", T = {z.Temperature:F1} °C, состав: {z.Comp}"
                  + "\nПКМ — редактировать";
    }

    void AddZone(FlowZone z)
    {
        zoneViews[z] = MakeZoneView(z);
        sketch.Zones.Add(z);
        UpdateContourChip();
    }

    void Field_LeftUp(object sender, MouseButtonEventArgs e)
    {
        if (!EnterConstructorIfAllowed()) return;
        if (weldDragging) { FinishWeldDrag(); return; }
        if (dragLine is not null) { FinishNodeDrag(); return; }
        if (tool == Tool.Spline && e.ClickCount == 2 && splinePoints is not null && splinePoints.Count >= 2)
        {
            var seg = new SplineSegment();
            foreach (var p in splinePoints) seg.Points.Add((p.X, p.Y));
            AddSegment(seg);
            splinePoints.Clear();
            if (rubberLine is not null) { Scene.Children.Remove(rubberLine); rubberLine = null; }
            Status.Foreground = Brushes.LightGreen;
            Status.Text = $"Сплайн добавлен ({seg.Points.Count} точек)";
        }
        if (gateStart is { } gs && gatePreview is not null)
        {
            var gw = ScreenToWorld(e.GetPosition(View));
            Scene.Children.Remove(gatePreview);
            gatePreview = null; gateStart = null;
            double glen = Math.Sqrt((gw.X - gs.X) * (gw.X - gs.X) + (gw.Y - gs.Y) * (gw.Y - gs.Y));
            if (glen >= 2.5 * (int)CellSize.Value) AddGate(new Gate { X1 = gs.X, Y1 = gs.Y, X2 = gw.X, Y2 = gw.Y });
            else
            {
                Status.Text = ""; Status.Foreground = Brushes.Orange;
                Status.Text = "Арматура слишком короткая — нужно не меньше двух ячеек";
            }
            return;
        }
        // завершение зоны при отпускании ЛКМ
        if (zoneStart is { } zs && zonePreview is not null)
        {
            var world = ScreenToWorld(e.GetPosition(View));
            if (Math.Abs(world.X - zs.X) > 5 && Math.Abs(world.Y - zs.Y) > 5)
                AddZone(new FlowZone
                {
                    X1 = zs.X, Y1 = zs.Y, X2 = world.X, Y2 = world.Y,
                });
            Scene.Children.Remove(zonePreview);
            zonePreview = null; zoneStart = null;
        }
    }

    void Field_MouseMove(object sender, MouseEventArgs e)
    {
        var screen = e.GetPosition(View);
        bool inside = screen.X >= 0 && screen.Y >= 0 && screen.X <= View.ActualWidth && screen.Y <= View.ActualHeight;
        if (!inside)
        {
            // Keep previews fixed while the pointer is outside the canvas, including on another monitor.
            HideCursorGuides();
            prevScreen = screen;
            return;
        }
        if (rubberLine is not null) rubberLine.Visibility = Visibility.Visible;
        if (zonePreview is not null) zonePreview.Visibility = Visibility.Visible;
        if (gatePreview is not null) gatePreview.Visibility = Visibility.Visible;
        CrossH.Visibility = CrossV.Visibility = Visibility.Visible;
        CrossH.X1 = 0; CrossH.X2 = View.ActualWidth; CrossH.Y1 = screen.Y; CrossH.Y2 = screen.Y;
        CrossV.Y1 = 0; CrossV.Y2 = View.ActualHeight; CrossV.X1 = screen.X; CrossV.X2 = screen.X;
        var world = ScreenToWorld(screen);
        if (hasLastSnap && CurrentSnapMask != SnapMask.None) ShowSnapIndicator();
        CoordBar.Text = $"X={world.X:F0}  Y={world.Y:F0}";
        CoordTip.Visibility = Visibility.Visible;
        CoordTipText.Text = $"{world.X:F0}; {world.Y:F0}";
        Canvas.SetLeft(CoordTip, screen.X + 14); Canvas.SetTop(CoordTip, screen.Y + 12);

        if (e.MiddleButton == MouseButtonState.Pressed)
        {
            panX += screen.X - prevScreen.X; panY += screen.Y - prevScreen.Y;
            ApplyTransform(); prevScreen = screen; return;
        }
        prevScreen = screen;

        if (weldDragging && weldGroup is not null)
        {
            if (e.LeftButton != MouseButtonState.Pressed) { FinishWeldDrag(); return; }
            double dx = world.X - weldPrev.X, dy = world.Y - weldPrev.Y;
            weldPrev = world;
            if (!NodeEdit.TryMoveWeld(sketch, weldGroup, dx, dy))
            {
                weldGroup = null; weldDragging = false; RebuildNodeLayer();
                Status.Foreground = Brushes.Orange;
                Status.Text = "Стык не сдвинуть: он опирается на середину другой стенки — контур разомкнулся бы";
                return;
            }
            foreach (var (l, _) in weldGroup) RebuildLineView(l);
            RebuildNodeLayer();
            Status.Foreground = Brushes.LightGreen;
            Status.Text = $"Стык: {weldGroup.Count} концов · отпустите ЛКМ — геометрия применится, расчёт останется остановленным";
            return;
        }

        if (dragLine is not null)
        {
            if (e.LeftButton != MouseButtonState.Pressed) { FinishNodeDrag(); return; }
            if (dragIndex >= 0 && dragIndex < dragLine.Nodes.Count)
            {
                dragLine.Nodes[dragIndex].X = world.X;
                dragLine.Nodes[dragIndex].Y = world.Y;
                RebuildLineView(dragLine);
                RebuildNodeLayer();
                NodeHint("отпустите ЛКМ — геометрия применится, расчёт останется остановленным");
            }
            return;
        }

        if (tool == Tool.Eraser && e.LeftButton == MouseButtonState.Pressed)
        {
            if (!EnterConstructorIfAllowed()) return;
            EraseAt(world);
            return;
        }
        if (tool == Tool.Line && pending is { } p0)
        {
            var p = world;
            if (OrthoOn.IsChecked == true)
            {
                if (Math.Abs(p.X - p0.X) > Math.Abs(p.Y - p0.Y)) p.Y = p0.Y; else p.X = p0.X;
            }
            rubberLine ??= AddRubber();
            rubberLine.Points = new PointCollection { p0, p };
        }
        else if (tool == Tool.Arc && arcPhase > 0)
        {
            rubberLine ??= AddRubber();
            var preview = new PointCollection();
            if (arcPhase == 1)
            {
                preview.Add(arcCenter);
                preview.Add(world);
            }
            else
            {
                double endAngle = Math.Atan2(world.Y - arcCenter.Y, world.X - arcCenter.X);
                var arcPreview = new SFDB_1.Fluid.ArcSegment { CX = arcCenter.X, CY = arcCenter.Y, Radius = arcRadius,
                    StartAngle = arcStartAngle, EndAngle = endAngle };
                foreach (var point in arcPreview.Chain()) preview.Add(new Point(point.X, point.Y));
            }
            rubberLine.Points = preview;
        }
        else if (tool == Tool.Ellipse && ellipsePhase > 0)
        {
            rubberLine ??= AddRubber();
            var preview = new PointCollection();
            if (ellipsePhase == 1)
            {
                preview.Add(ellCenter);
                preview.Add(world);
            }
            else
            {
                double dx = ellAxis1.X - ellCenter.X, dy = ellAxis1.Y - ellCenter.Y;
                double a = Math.Sqrt(dx * dx + dy * dy);
                double rotation = Math.Atan2(dy, dx);
                double b = Math.Abs(-(world.X - ellCenter.X) * Math.Sin(rotation)
                                     + (world.Y - ellCenter.Y) * Math.Cos(rotation));
                if (a > 0 && b > 0)
                {
                    var ellipsePreview = new EllipseSegment { CX = ellCenter.X, CY = ellCenter.Y,
                        A = a, B = b, Rotation = rotation };
                    foreach (var point in ellipsePreview.Chain()) preview.Add(new Point(point.X, point.Y));
                }
            }
            rubberLine.Points = preview;
        }
        if (gateStart is { } gs && gatePreview is not null)
        {
            gatePreview.X2 = world.X; gatePreview.Y2 = world.Y;
        }
        if (zoneStart is { } zs && zonePreview is not null)
        {
            zonePreview.Width = Math.Abs(world.X - zs.X);
            zonePreview.Height = Math.Abs(world.Y - zs.Y);
            Canvas.SetLeft(zonePreview, Math.Min(zs.X, world.X));
            Canvas.SetTop(zonePreview, Math.Min(zs.Y, world.Y));
        }
    }

    Polyline AddRubber()
    {
        var pl = new Polyline
        {
            Stroke = new SolidColorBrush(Color.FromArgb(150, 130, 160, 255)),
            StrokeThickness = 1.2, StrokeDashArray = new DoubleCollection { 4, 3 }
        };
        Canvas.SetZIndex(pl, 3);
        Scene.Children.Add(pl);
        return pl;
    }

    void Field_MouseLeave(object sender, MouseEventArgs e)
    {
        CrossH.Visibility = CrossV.Visibility = Visibility.Hidden;
        CoordTip.Visibility = Visibility.Hidden;
    }

    void Field_Wheel(object sender, MouseWheelEventArgs e)
    {
        double f = e.Delta > 0 ? 1.15 : 1 / 1.15;
        var p = e.GetPosition(View);
        panX = p.X - (p.X - panX) * f; panY = p.Y - (p.Y - panY) * f;
        zoom = Math.Clamp(zoom * f, 0.2, 8);
        ApplyTransform();
    }

    void Field_RightDown(object sender, MouseButtonEventArgs e)
    {
        // конец цепочки линий / отмена зоны / отмена арматуры
        bool wasBusy = pending is not null || gateStart is not null || zoneStart is not null;
        pending = null;
        if (rubberLine is not null) { Scene.Children.Remove(rubberLine); rubberLine = null; }
        if (gateStart is not null) { gateStart = null; if (gatePreview is not null) { Scene.Children.Remove(gatePreview); gatePreview = null; } }
        if (zoneStart is not null) { zoneStart = null; if (zonePreview is not null) { Scene.Children.Remove(zonePreview); zonePreview = null; } }
        if (wasBusy) return;   // ПКМ завершает незаконченное построение и не открывает меню

        var wp = e.GetPosition(Scene);
        var pick = sketch.PickAt(wp.X, wp.Y, zoom);
        switch (pick.Kind)
        {
            case PickKind.Node:
                if (!EnterConstructorIfAllowed()) return;
                activeLine = pick.Line;
                activeNode = pick.Index;
                DeleteActiveNode();
                return;
            case PickKind.Junction:
                // Решение владельца: стык не удаляется — иначе контур разомкнётся или потребуется
                // неоднозначное слияние характеристик двух стенок.
                Status.Foreground = Brushes.Orange;
                Status.Text = "Это стык стенок — он не удаляется. Удалите стенку ластиком или правьте её промежуточные узлы";
                return;
            case PickKind.Zone:
                if (tool == Tool.Eraser) { if (!EnterConstructorIfAllowed()) return; RemoveZone(pick.Zone!); }
                else EditZone(pick.Zone!);
                return;
            case PickKind.Wall:
                {
                    var wl = pick.Line!;
                    var wm = new ContextMenu { Style = (Style)FindResource("DarkContextMenu") };
                    var mi = new MenuItem { Header = $"Стенка: h = {wl.HWall:0.###} Вт/(м²·К), T = {wl.TWall:0.##} °C" };
                    mi.Style = (Style)FindResource("DarkMenuItem");
                    mi.Click += (_, _) => EditWall(wl);
                    wm.Items.Add(mi);
                    wm.Placement = PlacementMode.MousePoint;
                    wm.IsOpen = true;
                    return;
                }
        }
        // ПКМ по расчётной области — меню с параметрами точки (вектор/давление/расход/температура/состав)
        if (solver is not null && running)
        {
            var menu = BuildProbeMenu(wp);
            if (menu is not null)
            {
                menu.Placement = PlacementMode.MousePoint;
                menu.IsOpen = true;
            }
        }
    }

    /// <summary>Ближайшая стенка (линия эскиза) в пределах ~9 px экрана.</summary>
    LineSeg? NearestLine(Point wp, double radiusPx = 9)
    {
        double rad = radiusPx / Math.Max(0.05, zoom);
        LineSeg? best = null; double bd = rad;
        foreach (var l in sketch.Lines)
        {
            double d = DistToSeg(wp, l);
            if (d < bd) { bd = d; best = l; }
        }
        return best;
    }

    /// <summary>Параметры теплообмена стенки: h к среде за стенкой и её температура (по умолчанию 0,1 Вт/(м²·К) и 20 °C).</summary>
    void EditWall(LineSeg l)
    {
        if (!EnterConstructorIfAllowed()) return;
        var bg = new SolidColorBrush(Color.FromRgb(0x10, 0x13, 0x1A));
        var br = new SolidColorBrush(Color.FromRgb(0x3A, 0x41, 0x52));
        var fg = new SolidColorBrush(Color.FromRgb(0xE8, 0xEA, 0xF2));
        var mut = new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA6));
        var dlg = new Window
        {
            Title = "Параметры стенки", Width = 380, Height = 300, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
            Background = new SolidColorBrush(Color.FromRgb(0x19, 0x1C, 0x26)), Foreground = fg,
        };
        var sp = new StackPanel { Margin = new Thickness(14) };
        TextBlock Lab(string s) => new() { Text = s, Foreground = mut, FontSize = 12, Margin = new Thickness(0, 8, 0, 2) };
        TextBox Box(string s) => new()
        {
            Text = s, Background = bg, Foreground = fg, BorderBrush = br, Padding = new Thickness(4, 2, 4, 2),
            FontSize = 12,
        };
        sp.Children.Add(Lab("Имя стенки (подпись на схеме; пусто — показать h и T):"));
        var nBox = Box(l.Name);
        sp.Children.Add(nBox);
        sp.Children.Add(Lab("Коэффициент теплопередачи к среде за стенкой, Вт/(м²·К):"));
        var hBox = Box(l.HWall.ToString("0.###", CultureInfo.InvariantCulture));
        sp.Children.Add(hBox);
        sp.Children.Add(Lab("Температура среды за стенкой, °C:"));
        var tBox = Box(l.TWall.ToString("0.##", CultureInfo.InvariantCulture));
        sp.Children.Add(tBox);
        sp.Children.Add(new TextBlock
        {
            Text = "По умолчанию все стенки: h = 0,1 Вт/(м²·К), T = 20 °C. Внутренняя стенка (жидкость с обеих сторон) "
                 + "считается как 4 мм стали: её температура вычисляется по балансу тепловых потоков, заданная здесь T не применяется.",
            Foreground = mut, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0),
        });
        var ok = new Button
        {
            Content = "Применить", Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(10, 4, 10, 4),
            Background = new SolidColorBrush(Color.FromRgb(0x26, 0x2B, 0x38)), Foreground = fg, BorderBrush = br,
        };
        ok.Click += (_, _) =>
        {
            if (double.TryParse(hBox.Text.Trim().Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out var hv) && hv >= 0
                && double.TryParse(tBox.Text.Trim().Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out var tv))
            {
                l.HWall = Math.Clamp(hv, 0, 10000);
                l.TWall = Math.Clamp(tv, -200, 2000);
                l.Name = nBox.Text.Trim();
                dlg.DialogResult = true;
            }
            else hBox.Background = Brushes.IndianRed;
        };
        sp.Children.Add(ok);
        dlg.Content = sp;
        if (dlg.ShowDialog() != true) return;
        if (solver is not null)
        {
            lock (stepGate)   // смена параметров стенки не пересекается с фоновым шагом (B3)
            {
                Status.Text = sketch.TryApplyBoundary(solver, out var w)
                    ? $"   Стенка: h = {l.HWall:0.###} Вт/(м²·К), T = {l.TWall:0.##} °C — расчёт продолжается"
                    : $"   Параметры стенки не применены: {w}";
            }
        }
        else Status.Text = $"   Стенка: h = {l.HWall:0.###} Вт/(м²·К), T = {l.TWall:0.##} °C";
        RebuildNodeLayer();
    }

    /// <summary>Контекстное меню с параметрами течения в точке под курсором.</summary>
    ContextMenu? BuildProbeMenu(Point wp)
    {
        var s = solver!;
        int i = (int)((wp.X - s.OriginX) / s.Cell), j = (int)((wp.Y - s.OriginY) / s.Cell);
        if (i < 0 || j < 0 || i >= s.W || j >= s.H) return null;
        int k = j * s.W + i;
        if (s.Solid[k] != 0) return null;

        double fx = Math.Max(0, Math.Min(s.W - 1.001, (wp.X - s.OriginX) / s.Cell - 0.5));
        double fy = Math.Max(0, Math.Min(s.H - 1.001, (wp.Y - s.OriginY) / s.Cell - 0.5));
        double u = Bilin(s.CU, fx, fy, s.W, s.H), v = Bilin(s.CV, fx, fy, s.W, s.H);
        double p = Bilin(s.P, fx, fy, s.W, s.H), t = Bilin(s.T, fx, fy, s.W, s.H);
        double m = Math.Sqrt(u * u + v * v);

        // направление по румбам (экран: вверх — север) + дробная часть в градусах
        double ang = (Math.Atan2(u, -v) * 180 / Math.PI + 360) % 360;
        string[] rumbs = { "С", "СВ", "В", "ЮВ", "Ю", "ЮЗ", "З", "СЗ" };
        string dir = $"{rumbs[(int)Math.Round(ang / 45) % 8]} {ang:F0}°";

        double q = s.FlowRateAt(k);       // объёмный расход через ячейку, м³/с
        double rho = Bilin(s.Rho, fx, fy, s.W, s.H);   // плотность смеси по компонентам, кг/м³
        var fr = new List<string>();
        for (int c = 0; c < Components.Count; c++)
            if (s.F[c][k] >= 0.005)
                fr.Add(c == Components.MechIndex
                    ? $"{Components.All[c].Name}: {s.F[c][k] * 1e6:F0} ppm"
                    : $"{Components.All[c].Name}: {s.F[c][k] * 100:F1} %");

        var itemStyle = (Style)FindResource("DarkMenuItem");
        MenuItem Item(string txt) => new()
        {
            Header = txt,
            IsEnabled = false,
            FontWeight = FontWeights.Normal,
            Style = itemStyle,
        };
        var menu = new ContextMenu { Style = (Style)FindResource("DarkContextMenu") };
        menu.Items.Add(Item($"Точка ({wp.X:F0}; {wp.Y:F0})"));
        menu.Items.Add(Item($"Вектор: {dir}, |U| = {m:F2} м/с"));
        menu.Items.Add(Item($"Давление: {Components.KPaToAti(p / 1000):F4} ати"));
        menu.Items.Add(Item($"Плотность: {rho:F3} кг/м³"));
        double cLoc = Bilin(s.C, fx, fy, s.W, s.H), maLoc = Bilin(s.Ma, fx, fy, s.W, s.H);
        menu.Items.Add(Item($"Скорость звука: {cLoc:F1} м/с, число Маха: {maLoc:F3}"));
        menu.Items.Add(Item($"Расход: {q * 1000:F4} л/с ({q * 3600:F2} м³/ч)"));
        menu.Items.Add(Item($"Температура: {t:F1} °C"));
        menu.Items.Add(Item("Состав: " + (fr.Count > 0 ? string.Join(", ", fr) : "—")));
        return menu;
    }

    void Field_KeyDown(object sender, KeyEventArgs e)
    {
        // Do not consume editing shortcuts while focus is in an input control.
        if (e.OriginalSource is System.Windows.Controls.TextBox
            || e.OriginalSource is System.Windows.Controls.ComboBox
            || e.OriginalSource is System.Windows.Controls.Slider) return;
        if (e.Key == Key.Escape)
        {
            pending = null;
            if (rubberLine is not null) { Scene.Children.Remove(rubberLine); rubberLine = null; }
            ClearNodeEdit();
            RebuildNodeLayer();
            return;
        }
        if (e.Key == Key.Delete)
        {
            if (trimBoundary is not null)
            {
                var wp = Mouse.GetPosition(View);
                var world = ScreenToWorld(wp);
                var pick = sketch.PickAt(world.X, world.Y, zoom);
                if (pick.Kind == PickKind.Wall && pick.Segment is not null
                    && !ReferenceEquals(pick.Segment, trimBoundary))
                {
                    sketch.Segments.Remove(pick.Segment);
                    if (segmentViews.Remove(pick.Segment, out var sv)) Scene.Children.Remove(sv);
                    if (pick.Segment is SFDB_1.Fluid.LineSegment ls && ls.LegacyRef is not null)
                    {
                        sketch.Lines.Remove(ls.LegacyRef);
                        if (lineViews.Remove(ls.LegacyRef, out var lv)) Scene.Children.Remove(lv);
                    }
                    trimBoundary = null;
                    InvalidateResults("Сегмент удалён (trim-режим)");
                    Status.Foreground = Brushes.LightGreen;
                    Status.Text = "Сегмент удалён · нажмите ▶ ПУСК для расчёта";
                    e.Handled = true; return;
                }
            }
            if (weldGroup is not null)
            {
                Status.Foreground = Brushes.Orange;
                Status.Text = "Это стык стенок — он не удаляется. Удалите стенку ластиком или правьте её промежуточные узлы";
            }
            else if (NodeEdit.CanDeleteNode(activeLine, activeNode)) DeleteActiveNode();
            else Undo_Click(sender, e);
            e.Handled = true; return;
        }
        if (!GeometryEditable)
        {
            if (e.Key is Key.W or Key.J or Key.Tab or Key.Insert or Key.Delete or Key.T or Key.Enter or Key.Left or Key.Right or Key.Up or Key.Down)
            { EnterConstructorIfAllowed(); e.Handled = true; }
            return;
        }
        double step = (SnapOn.IsChecked == true ? SnapStep : 1.0)
            * ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 10 : 1);
        switch (e.Key)
        {
            case Key.W: CycleWall(); e.Handled = true; return;
            case Key.J: CycleWeld(); e.Handled = true; return;
            case Key.Tab:
                if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                {
                    if (trimBoundary is null)
                    {
                        Status.Foreground = Brushes.Orange;
                        Status.Text = "Trim: сначала выберите границу (T)";
                        e.Handled = true; return;
                    }
                    CycleTrimTarget();
                    e.Handled = true; return;
                }
                CycleNode(); e.Handled = true; return;
            case Key.Insert: InsertNodeByKey(); e.Handled = true; return;
            case Key.Left: MoveActiveOrWeld(-step, 0); e.Handled = true; return;
            case Key.Right: MoveActiveOrWeld(step, 0); e.Handled = true; return;
            case Key.Up: MoveActiveOrWeld(0, -step); e.Handled = true; return;
            case Key.Down: MoveActiveOrWeld(0, step); e.Handled = true; return;
            case Key.Enter:
                if (trimBoundary is null)
                {
                    Status.Foreground = Brushes.Orange;
                    Status.Text = "Trim: сначала выберите границу (T)";
                    e.Handled = true; return;
                }
                goto case Key.T;
            case Key.T:
                if (!GeometryEditable) { EnterConstructorIfAllowed(); e.Handled = true; return; }
                if (trimBoundary is null)
                {
                    var wp = Mouse.GetPosition(View);
                    var world = ScreenToWorld(wp);
                    var pick = sketch.PickAt(world.X, world.Y, zoom);
                    if (pick.Kind == PickKind.Wall && pick.Segment is not null)
                    {
                        trimBoundary = pick.Segment;
                        Status.Foreground = Brushes.LightGreen;
                        Status.Text = "Trim: граница выбрана · Shift+Tab — цель, Enter/T — обрезать, Esc — снять";
                    }
                    else
                    {
                        Status.Foreground = Brushes.Orange;
                        Status.Text = "Trim: кликните по стенке-границе или выберите её мышью";
                    }
                }
                else
                {
                    var wp = Mouse.GetPosition(View);
                    var world = ScreenToWorld(wp);
                    var pick = sketch.PickAt(world.X, world.Y, zoom);
                    if (pick.Kind == PickKind.Wall && pick.Segment is not null
                        && !ReferenceEquals(pick.Segment, trimBoundary))
                    {
                        var hits = FindTrimIntersections(trimBoundary, pick.Segment);
                        if (hits.Count > 0)
                        {
                            var best = NearestHitToCenter(hits, pick.Segment);
                            bool ok = sketch.Trim(trimBoundary, pick.Segment, best.X, best.Y);
                            if (ok)
                            {
                                RebuildAllSegmentViews();
                                InvalidateResults("Trim выполнен (клавиатура)");
                                Status.Foreground = Brushes.LightGreen;
                                Status.Text = $"Сегмент обрезан в ({best.X:F0};{best.Y:F0}) · нажмите ▶ ПУСК для расчёта";
                            }
                            else
                            {
                                Status.Foreground = Brushes.Orange;
                                Status.Text = "Trim не выполнен: разрезание не удалось";
                            }
                        }
                        else
                        {
                            Status.Foreground = Brushes.Orange;
                            Status.Text = "Trim: пересечение границы и цели не найдено";
                        }
                    }
                    else
                    {
                        Status.Foreground = Brushes.Orange;
                        Status.Text = "Trim: выберите цель (Shift+Tab) или снимите режим (Esc)";
                    }
                }
                e.Handled = true; return;
        }
    }

    void CycleTrimTarget()
    {
        if (trimBoundary is null) return;
        var candidates = new List<SketchSegment>();
        foreach (var seg in sketch.Segments)
            if (!ReferenceEquals(seg, trimBoundary) && FindTrimIntersections(trimBoundary, seg).Count > 0)
                candidates.Add(seg);
        if (candidates.Count == 0)
        {
            Status.Foreground = Brushes.Orange;
            Status.Text = "Trim: нет сегментов, пересекающих выбранную границу";
            return;
        }
        Status.Foreground = Brushes.LightGreen;
        Status.Text = $"Trim: {candidates.Count} целей · Shift+Tab — следующая, Enter/T — обрезать";
    }

    static List<(double X, double Y)> FindTrimIntersections(SketchSegment boundary, SketchSegment target)
    {
        var hits = new List<(double X, double Y)>();
        var boundaryChain = boundary.Chain();
        var targetChain = target.Chain();
        for (int i = 0; i + 1 < boundaryChain.Length; i++)
            for (int j = 0; j + 1 < targetChain.Length; j++)
                hits.AddRange(SFDB_1.Fluid.Intersections.LineLine(
                    boundaryChain[i].X, boundaryChain[i].Y, boundaryChain[i + 1].X, boundaryChain[i + 1].Y,
                    targetChain[j].X, targetChain[j].Y, targetChain[j + 1].X, targetChain[j + 1].Y));
        return hits;
    }

    static (double X, double Y) NearestHitToCenter(List<(double X, double Y)> hits, SketchSegment seg)
    {
        var chain = seg.Chain();
        double cx = 0, cy = 0;
        foreach (var p in chain) { cx += p.X; cy += p.Y; }
        cx /= chain.Length; cy /= chain.Length;
        var best = hits[0]; double bd = (best.X-cx)*(best.X-cx)+(best.Y-cy)*(best.Y-cy);
        foreach (var h in hits)
        {
            double d = (h.X-cx)*(h.X-cx)+(h.Y-cy)*(h.Y-cy);
            if (d < bd) { bd = d; best = h; }
        }
        return best;
    }

    void RebuildAllSegmentViews()
    {
        segmentViews.Clear();
        foreach (var v in Scene.Children.OfType<Shape>().Where(s => Canvas.GetZIndex(s) == 2).ToList())
            Scene.Children.Remove(v);
        foreach (var seg in sketch.Segments)
        {
            var view = new Polyline { Stroke = Brushes.White, StrokeThickness = 1.6 / zoom };
            foreach (var p in seg.Chain()) view.Points.Add(new Point(p.X, p.Y));
            Canvas.SetZIndex(view, 2);
            Scene.Children.Add(view);
            segmentViews[seg] = view;
        }
        lineViews.Clear();
        foreach (var l in sketch.Lines) lineViews[l] = MakeLineView(l);
    }

    void Undo_Click(object s, RoutedEventArgs e)
    {
        if (!EnterConstructorIfAllowed()) return;
        if (sketch.Lines.Count > 0)
        {
            var l = sketch.Lines[^1];
            sketch.Lines.RemoveAt(sketch.Lines.Count - 1);
            if (lineViews.Remove(l, out var v)) Scene.Children.Remove(v);
        }
        else if (sketch.Zones.Count > 0)
        {
            var z = sketch.Zones[^1];
            sketch.Zones.RemoveAt(sketch.Zones.Count - 1);
            if (zoneViews.Remove(z, out var v)) Scene.Children.Remove(v);
        }
        UpdateContourChip();
    }

    int PruneAndRefresh()
    {
        int n = sketch.PruneDangling();
        if (n > 0)
        {
            // перестроить представление линий по актуальному списку
            foreach (var v in lineViews.Values) Scene.Children.Remove(v);
            lineViews.Clear();
            foreach (var l in sketch.Lines) lineViews[l] = MakeLineView(l);
        }
        return n;
    }

    // шероховатость стенок: справочный список материалов, цифры вшиты
    readonly (string name, double mm)[] RoughItems =
    {
        ("Стекло, медь (тянутая)", 0.0015),
        ("Сталь тянутая", 0.015),
        ("Сталь новая (бесшовная)", 0.045),
        ("Сталь старая (ржавая)", 0.15),
        ("Чугун", 0.26),
        ("Бетон", 1.0),
    };
    double roughMm = 0.045;

    void Rough_Changed(object sender, SelectionChangedEventArgs e)
    {
        int i = RoughBox.SelectedIndex;
        if (i < 0 || i >= RoughItems.Length) return;
        roughMm = RoughItems[i].mm;
        RoughLab.Text = $"ε = {roughMm.ToString("0.####", CultureInfo.InvariantCulture)} мм ({RoughItems[i].name})";
        if (solver is not null) solver.RoughnessMm = roughMm;
    }

    void UpdateContourChip()
    {
        bool closed = sketch.IsClosed();
        ContourChip.Text = sketch.Lines.Count == 0 ? "Контур: —"
            : closed ? $"Контур: замкнут ({sketch.Lines.Count} линий, портов: {sketch.Zones.Count})"
            : $"Контур: НЕ замкнут ({sketch.Lines.Count})";
        ContourChip.Foreground = closed ? Brushes.LightGreen : (sketch.Lines.Count == 0 ? Brushes.White : Brushes.Orange);
        RefreshPortList();
        RefreshGateList();
    }

    // ---------- Арматура (задвижки на стенке канала) ----------

    Line MakeGateView(Gate gt)
    {
        var view = new Line
        {
            X1 = gt.X1, Y1 = gt.Y1, X2 = gt.X2, Y2 = gt.Y2,
            Stroke = gt.IsOpen ? Brushes.LightGreen : Brushes.IndianRed,
            StrokeThickness = 3,
            StrokeDashArray = gt.IsOpen ? null : new DoubleCollection { 2, 2 },
        };
        view.MouseRightButtonDown += (o, ev) =>
        {
            ev.Handled = true;
            var menu = new ContextMenu { Style = (Style)FindResource("DarkContextMenu") };
            var miT = new MenuItem
            {
                Header = gt.IsOpen ? "Закрыть (стенка)" : "Открыть (проход)",
                Style = (Style)FindResource("DarkMenuItem"),
            };
            miT.Click += (_, _) => SetGateOpen(gt, !gt.IsOpen, view);
            var miD = new MenuItem { Header = "Удалить арматуру", Style = (Style)FindResource("DarkMenuItem") };
            miD.Click += (_, _) => RemoveGate(gt);
            menu.Items.Add(miT); menu.Items.Add(miD);
            menu.Placement = PlacementMode.MousePoint;
            menu.IsOpen = true;
        };
        Canvas.SetZIndex(view, 4);
        Scene.Children.Add(view);
        return view;
    }

    void AddGate(Gate gt)
    {
        gateViews[gt] = MakeGateView(gt);
        sketch.Gates.Add(gt);
        UpdateContourChip();
        Status.Text = ""; Status.Foreground = Brushes.LightGreen;
        Status.Text = gt.IsOpen ? "Арматура добавлена: открыта (проход)" : "Арматура добавлена: закрыта (стенка)";
    }

    void RemoveGate(Gate gt)
    {
        if (gateViews.Remove(gt, out var v)) Scene.Children.Remove(v);
        sketch.Gates.Remove(gt);
        UpdateContourChip();
        Status.Text = "Стерта арматура";
        if (solver is not null && !sketch.TryApplyBoundary(solver, out var warn))
            Status.Text += " · " + (warn ?? "");
    }

    void SetGateOpen(Gate gt, bool open, Line view)
    {
        if (gt.IsOpen == open) return;
        gt.IsOpen = open;
        if (solver is not null && !sketch.TryApplyBoundary(solver, out var warn))
        {
            gt.IsOpen = !open;                       // откат: например, проём короче двух ячеек
            RefreshGateList();
            Status.Text = ""; Status.Foreground = Brushes.Orange;
            Status.Text = "Нельзя: " + (warn ?? "переключение недопустимо");
            return;
        }
        view.Stroke = gt.IsOpen ? Brushes.LightGreen : Brushes.IndianRed;
        view.StrokeDashArray = gt.IsOpen ? null : new DoubleCollection { 2, 2 };
        RefreshGateList();
        Status.Text = ""; Status.Foreground = Brushes.LightGreen;
        Status.Text = $"Арматура {(gt.IsOpen ? "открыта (проход)" : "закрыта (стенка)")} — расчёт продолжается";
    }

    void RefreshGateList()
    {
        if (GateList is null) return;
        GateList.Children.Clear();
        for (int i = 0; i < sketch.Gates.Count; i++)
        {
            var gt = sketch.Gates[i];
            var cb = new CheckBox
            {
                IsChecked = gt.IsOpen,
                FontSize = 13,
                Width = 26,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = gt.IsOpen ? Brushes.LightGreen : Brushes.Gray,
                ToolTip = "Зелёный — арматура открыта (проход); выключен — закрыта (стенка)",
            };
            var tb = new TextBlock
            {
                Text = $"Задвижка {i + 1}: {(gt.IsOpen ? "открыта" : "закрыта")}",
                Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xEA, 0xF2)),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0),
            };
            var menu = new ContextMenu { Style = (Style)FindResource("DarkContextMenu") };
            var miT = new MenuItem { Header = "Открыть / закрыть", Style = (Style)FindResource("DarkMenuItem") };
            miT.Click += (_, _) => { if (gateViews.TryGetValue(gt, out var v)) SetGateOpen(gt, !gt.IsOpen, v); };
            var miD = new MenuItem { Header = "Удалить арматуру", Style = (Style)FindResource("DarkMenuItem") };
            miD.Click += (_, _) => RemoveGate(gt);
            menu.Items.Add(miT); menu.Items.Add(miD);
            tb.ContextMenu = menu;

            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(cb, 0); Grid.SetColumn(tb, 1);
            g.Children.Add(cb); g.Children.Add(tb);
            GateList.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x19, 0x1C, 0x26)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x30, 0x40)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 3, 6, 3),
                Margin = new Thickness(2, 3, 0, 0),
                Child = g,
            });
            cb.Checked += (_, _) => { if (gateViews.TryGetValue(gt, out var v)) SetGateOpen(gt, true, v); };
            cb.Unchecked += (_, _) => { if (gateViews.TryGetValue(gt, out var v)) SetGateOpen(gt, false, v); };
        }
        if (sketch.Gates.Count == 0)
            GateList.Children.Add(new TextBlock
            {
                Text = "арматуры нет — поставьте «▣ Арматура»",
                Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA6)),
                FontSize = 11,
                Margin = new Thickness(2, 2, 0, 0),
            });
    }

    // ---------- Правая панель: список портов с тумблерами (открыт / заглушён) ----------

    void RefreshPortList()
    {
        if (PortList is null) return;
        PortList.Children.Clear();
        for (int i = 0; i < sketch.Zones.Count; i++)
        {
            var z = sketch.Zones[i];
            var cb = new CheckBox
            {
                IsChecked = z.IsOpen,
                FontSize = 13,
                Width = 26,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = z.IsOpen ? Brushes.LightGreen : Brushes.Gray,
                ToolTip = "Зелёный — порт открыт; выключен — заглушён (ячейки порта становятся стенкой)",
            };
            var tb = new TextBlock
            {
                Text = $"Порт {i + 1}: {Components.KPaToAti(z.Pressure):F2} ати · {z.Temperature:F0} °C",
                Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xEA, 0xF2)),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0),
                ToolTip = $"Порт {(z.IsOpen ? "открыт" : "заглушён")}: P = {Components.KPaToAti(z.Pressure):F4} ати, "
                        + $"T = {z.Temperature:F1} °C, состав: {z.Comp}",
            };

            var menu = new ContextMenu { Style = (Style)FindResource("DarkContextMenu") };
            var miEdit = new MenuItem { Header = "Изменить…", Style = (Style)FindResource("DarkMenuItem") };
            miEdit.Click += (_, _) => EditZone(z);
            var miDel = new MenuItem { Header = "Удалить порт", Style = (Style)FindResource("DarkMenuItem") };
            miDel.Click += (_, _) => RemoveZone(z);
            menu.Items.Add(miEdit); menu.Items.Add(miDel);
            tb.ContextMenu = menu;

            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(cb, 0); Grid.SetColumn(tb, 1);
            g.Children.Add(cb); g.Children.Add(tb);

            PortList.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x19, 0x1C, 0x26)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x30, 0x40)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 3, 6, 3),
                Margin = new Thickness(2, 3, 0, 0),
                Child = g,
            });

            cb.Checked += (_, _) => SetPortOpen(z, true, cb);
            cb.Unchecked += (_, _) => SetPortOpen(z, false, cb);
        }
        if (sketch.Zones.Count == 0)
            PortList.Children.Add(new TextBlock
            {
                Text = "портов нет — поставьте «⊙ Порт»",
                Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA6)),
                FontSize = 11,
                Margin = new Thickness(2, 2, 0, 0),
            });
    }

    /// <summary>Тумблер порта (открыт/заглушён). Warm-start: решатель продолжает без сброса полей.</summary>
    void SetPortOpen(FlowZone z, bool open, CheckBox cb)
    {
        if (z.IsOpen == open) return;
        if (!EnterConstructorIfAllowed()) { cb.IsChecked = z.IsOpen; return; }
        z.IsOpen = open;
        string note = "";
        if (solver is not null)
        {
            lock (stepGate)   // B3: смена границ не пересекается с фоновым шагом
            {
                if (!sketch.TryApplyBoundary(solver, out var warn))
                {
                    z.IsOpen = !open; // откат: например, закрыли последний порт
                    Status.Text = ""; Status.Foreground = Brushes.Orange;
                    Status.Text = "Нельзя: " + (warn ?? "краевое условие невыполнимо");
                    cb.IsChecked = z.IsOpen;
                    cb.Foreground = z.IsOpen ? Brushes.LightGreen : Brushes.Gray;
                    return;
                }
                note = warn ?? "";
            }
        }
        UpdateZoneTip(z);
        cb.IsChecked = z.IsOpen;
        cb.Foreground = z.IsOpen ? Brushes.LightGreen : Brushes.Gray;
        Status.Text = ""; Status.Foreground = Brushes.LightGreen;
        Status.Text = $"Порт {(z.IsOpen ? "открыт" : "заглушён")} — расчёт продолжается" + (note.Length > 0 ? " · " + note : "");
    }

    // ---------- Сохранить / Открыть ----------

    void Save_Click(object s, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Filter = "Эскиз SFDB (*.sfdb.json)|*.sfdb.json",
            FileName = "течение.sfdb.json"
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            // B5: атомная запись — сбой посреди записи не уничтожает существующий файл; .bak хранит прошлую версию
            string json = SketchJson();
            SketchStore.SaveAtomic(dlg.FileName, json);
            lastSavedJson = json;
            SketchStore.ClearAutosave();   // работа сохранена — автосохранение больше не нужно
            Status.Text = ""; Status.Foreground = Brushes.LightGreen;
            Status.Text = $"Сохранено: {System.IO.Path.GetFileName(dlg.FileName)}";
        }
        catch (Exception ex) { Status.Text = "Ошибка сохранения: " + ex.Message; }
    }

    void StartAutosave()
    {
        autosaveTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
        autosaveTimer.Tick += (_, _) =>
        {
            try
            {
                string json = SketchJson();
                if (json == lastAutosavedJson || json == lastSavedJson) return;   // не пишем, если не менялось или уже сохранено в файл
                if (SketchStore.TryWriteAutosave(json, out _)) lastAutosavedJson = json;
            }
            catch { }   // автосохранение не имеет права ронять расчёт
        };
        autosaveTimer.Start();
    }

    void MainWindow_Loaded(object? sender, RoutedEventArgs e)
    {
        string? auto = SketchStore.ReadAutosave();
        if (auto is null) return;
        var t = SketchStore.AutosaveTime();
        var res = MessageBox.Show(
            $"Найдено автосохранение от {t:dd.MM.yyyy HH:mm}.\nВосстановить эскиз?",
            "SFDB_1 — восстановление", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (res == MessageBoxResult.Yes)
        {
            if (LoadSketchJson(auto, out _))
            {
                lastSavedJson = "";      // восстановленное ещё не сохранено в файл — спросим при выходе
                Status.Foreground = Brushes.LightGreen;
                Status.Text = "Восстановлено автосохранение — не забудьте сохранить эскиз";
            }
            else MessageBox.Show("Автосохранение повреждено — не загружено.", "SFDB_1",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else SketchStore.ClearAutosave();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (closeConfirmed) return;
        string json;
        try { json = SketchJson(); } catch { json = lastSavedJson; }
        if (json != lastSavedJson)
        {
            var res = MessageBox.Show("Эскиз изменён. Сохранить перед выходом?",
                "SFDB_1 — выход", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (res == MessageBoxResult.Cancel) { e.Cancel = true; return; }
            if (res == MessageBoxResult.Yes)
            {
                var dlg = new SaveFileDialog { Filter = "Эскиз SFDB (*.sfdb.json)|*.sfdb.json", FileName = "течение.sfdb.json" };
                if (dlg.ShowDialog(this) != true) { e.Cancel = true; return; }
                try { SketchStore.SaveAtomic(dlg.FileName, json); lastSavedJson = json; }
                catch (Exception ex)
                {
                    MessageBox.Show("Не удалось сохранить: " + ex.Message + "\nВыход отменён.",
                        "SFDB_1", MessageBoxButton.OK, MessageBoxImage.Warning);
                    e.Cancel = true; return;
                }
            }
        }
        closeConfirmed = true;
        running = false;
        autosaveTimer?.Stop();
        cellRestartTimer?.Stop();
        SketchStore.ClearAutosave();
    }

    bool LoadSketchJson(string json, out int pruned)
    {
        pruned = 0;
        try
        {
            var loaded = JsonSerializer.Deserialize<Sketch>(json, JsonOpt);
            if (loaded is null) throw new Exception("файл пуст");
            running = false; StartBtn.Content = "▶ ПУСК";
            uiMode = UiMode.Constructor;
            restartNote = "";
            foreach (var v in lineViews.Values) Scene.Children.Remove(v);
            foreach (var v in zoneViews.Values) Scene.Children.Remove(v);
            foreach (var v in segmentViews.Values) Scene.Children.Remove(v);
            lineViews.Clear(); zoneViews.Clear(); segmentViews.Clear();
            if (fieldImage is not null) { Scene.Children.Remove(fieldImage); fieldImage = null; }
            solverGen++; stepping = false; solver = null; fieldBmp = null; pending = null; splinePoints = null; bezierPoints = null;
            if (rubberLine is not null) { Scene.Children.Remove(rubberLine); rubberLine = null; }
            foreach (var v in gateViews.Values) Scene.Children.Remove(v);
            gateViews.Clear();
            vecDraw.Children.Clear();
            ClearNodeEdit();
            // The model replaces sketch contents (B7); the window only rebuilds the views.
            sketch.ReplaceWith(loaded);
            sketch.RebuildLegacyLinks();   // Restore links omitted by JSON serialization.
            foreach (var l in sketch.Lines) lineViews[l] = MakeLineView(l);
            foreach (var seg in sketch.Segments) segmentViews[seg] = MakeSegmentView(seg);
            foreach (var z in sketch.Zones) zoneViews[z] = MakeZoneView(z);
            foreach (var gt in sketch.Gates) gateViews[gt] = MakeGateView(gt);
            pruned = PruneAndRefresh();
            UpdateContourChip();
            ApplyUiMode();   // B11: ПОСЛЕ замены линий — метки строятся по НОВОМУ эскизу
            return true;
        }
        catch (Exception ex) { Status.Text = "Ошибка открытия: " + ex.Message; return false; }
    }

    void OpenSketchFromFile(string path)
    {
        try
        {
            string json = File.ReadAllText(path);
            if (LoadSketchJson(json, out int pruned))
            {
                lastSavedJson = SketchJson();
                SketchStore.ClearAutosave();
                Status.Foreground = Brushes.LightGreen;
                Status.Text = $"Открыто: {System.IO.Path.GetFileName(path)}" +
                    (pruned > 0 ? $" · удалено висячих линий: {pruned}" : "");
                View.Focus();
            }
        }
        catch (Exception ex) { Status.Text = "Ошибка открытия: " + ex.Message; }
    }

    void Open_Click(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Эскиз SFDB (*.sfdb.json)|*.sfdb.json" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            string json = File.ReadAllText(dlg.FileName);
            if (!LoadSketchJson(json, out int pruned)) return;
            lastSavedJson = SketchJson();
            SketchStore.ClearAutosave();
            Status.Text = ""; Status.Foreground = Brushes.LightGreen;
            Status.Text = $"Открыто: {System.IO.Path.GetFileName(dlg.FileName)}" +
                (pruned > 0 ? $" · удалено висячих линий: {pruned}" : "");
        }
        catch (Exception ex) { Status.Text = "Ошибка открытия: " + ex.Message; }
    }

    // ---------- ПУСК / СТОП ----------

    void StartStop_Click(object s, RoutedEventArgs e)
    {
        if (running)
        {
            running = false; StartBtn.Content = "▶ ПУСК";
            uiMode = UiMode.Constructor;
            restartNote = "";
            SetModeBadge(false, "КОНСТРУКТОР · расчёт остановлен");
            ApplyUiMode();
            return;
        }
        SetModeBadge(false, "ДИНАМИКА · расчёт…");

        if (!sketch.IsClosed())
        {
            int pruned = PruneAndRefresh();
            if (pruned > 0)
            {
                Status.Text = ""; Status.Foreground = Brushes.LightGreen;
                Status.Text = $"Автоочистка: удалено висячих линий: {pruned}";
            }
        }
        int cell = (int)CellSize.Value;
        var solver = sketch.BuildSolver(cell, out var warn);
        if (solver is null)
        {
            Status.Text = warn ?? "Ошибка построения";
            SetModeBadge(false, "НЕ РАССЧИТАНО");
            return;
        }

        solverGen++; stepping = false;
        solver.RoughnessMm = roughMm;
        this.solver = solver;
        histU.Clear(); histP.Clear(); frame = 0;
        steady = false; prevSumU = -1; steadyFrames = 0;
        int w = solver.W, h = solver.H, px = solver.Cell;
        // адаптивный суперсэмплинг: ячейка от 1 px должна оставаться быстрой
        SS = w * h > 120_000 ? 1 : w * h > 40_000 ? 2 : 3;
        // битмап с суперсэмплингом: SS×SS пикселей на ячейку → гладкая картинка
        fieldBmp = new WriteableBitmap(w * SS, h * SS, 96, 96, PixelFormats.Bgr24, null);
        if (fieldImage is null)
        {
            fieldImage = new Image { Source = fieldBmp, Stretch = Stretch.Fill, Width = w * px, Height = h * px };
            RenderOptions.SetBitmapScalingMode(fieldImage, BitmapScalingMode.HighQuality);
            Canvas.SetZIndex(fieldImage, 0);
            Scene.Children.Add(fieldImage);
        }
        else { fieldImage.Source = fieldBmp; fieldImage.Width = w * px; fieldImage.Height = h * px; }
        Canvas.SetLeft(fieldImage, solver.OriginX); Canvas.SetTop(fieldImage, solver.OriginY);

        // оверлей векторов: сглаженные стрелки WPF в мировых координатах
        if (vecLayer is null)
        {
            vecLayer = new Image { IsHitTestVisible = false, Stretch = Stretch.None };
            Canvas.SetZIndex(vecLayer, 5);
            Scene.Children.Add(vecLayer);
        }
        vecLayer.Stretch = Stretch.None;
        vecLayer.Width = w * px; vecLayer.Height = h * px;
        Canvas.SetLeft(vecLayer, solver.OriginX); Canvas.SetTop(vecLayer, solver.OriginY);
        vecLayer.Source = new DrawingImage(vecDraw);
        vecDraw.Children.Clear();

        running = true;
        uiMode = UiMode.Calculation;
        ApplyUiMode();
        StartBtn.Content = "■ СТОП";
        Status.Text = "";
        Status.Foreground = Brushes.LightGreen;
        Status.Text = $"РЕЖИМ РАСЧЁТА · сетка {w}×{h} · ячейка {cell}px · правка геометрии запрещена";
    }

    // ---------- Отрисовка ----------

    // зелёный (min) → жёлтый → красный (max)
    static (byte r, byte g, byte b) ColorMap(double t)
    {
        t = Math.Clamp(t, 0, 1);
        if (t < 0.5)
        {
            double u = t / 0.5;
            return ((byte)(70 + 130 * u), (byte)(190 - 8 * u), (byte)(60 - 30 * u));
        }
        double v = (t - 0.5) / 0.5;
        return ((byte)(200 + 40 * v), (byte)(182 - 122 * v), (byte)(30));
    }

    /// <summary>Точка лежит внутри открытой области с отступом от стенок.</summary>
    static bool IsFluidPoint(FluidSolver s, double x, double y, double margin = 0.12)
    {
        double gx = x / s.Cell, gy = y / s.Cell;
        int ci = (int)Math.Floor(gx), cj = (int)Math.Floor(gy);
        if (ci < 0 || cj < 0 || ci >= s.W || cj >= s.H) return false;
        if (s.Solid[cj * s.W + ci] != 0) return false;
        double fx = gx - ci, fy = gy - cj;
        if (fx < margin && (ci == 0 || s.Solid[cj * s.W + ci - 1] != 0)) return false;
        if (fx > 1 - margin && (ci + 1 >= s.W || s.Solid[cj * s.W + ci + 1] != 0)) return false;
        if (fy < margin && (cj == 0 || s.Solid[(cj - 1) * s.W + ci] != 0)) return false;
        if (fy > 1 - margin && (cj + 1 >= s.H || s.Solid[(cj + 1) * s.W + ci] != 0)) return false;
        return true;
    }

    /// <summary>Вся стрелка (стержень + головка) целиком лежит в открытой области.</summary>
    static bool ArrowFits(FluidSolver s, double x0, double y0, double dx, double dy, double L)
    {
        double hl = Math.Clamp(L * 0.45, 2.5, 8), hw = hl * 0.42;
        double ex = x0 + dx * L, ey = y0 + dy * L;
        if (!IsFluidPoint(s, ex, ey)) return false;
        if (!IsFluidPoint(s, ex - dx * hl - dy * hw, ey - dy * hl + dx * hw)) return false;
        if (!IsFluidPoint(s, ex - dx * hl + dy * hw, ey - dy * hl - dx * hw)) return false;
        int steps = Math.Max(2, (int)(L / (0.4 * s.Cell)));
        for (int t = 1; t <= steps; t++)
        {
            double q = L * t / steps;
            if (!IsFluidPoint(s, x0 + dx * q, y0 + dy * q)) return false;
        }
        return true;
    }

    /// <summary>Векторный оверлей: стрелки строго внутри канала, не заходят за стенки.</summary>
    void UpdateVectors()
    {
        var snapV = solver is null ? null : System.Threading.Volatile.Read(ref solver.Snap);
        if (snapV is null) { vecDraw.Children.Clear(); return; }   // не оставлять устаревший оверлей
        vecDraw.Children.Clear();
        if (solver is null) return;
        var s = solver;
        double vscale = 14 / Math.Max(0.2, lastVmax);      // мировых px на ед. скорости
        double th = Math.Clamp(1.2 / zoom, 0.6, 3);        // тонкая линия в мировых px
        int step = Math.Max(5, s.W / 50);                  // шаг узлов в ячейках
        double maxLen = Math.Min(18, 1.8 * s.Cell);        // не длиннее ~2 ячеек, чтобы не пересекать стенки
        var pen = new Pen(Brushes.White, th) { EndLineCap = PenLineCap.Round };
        for (int j = step / 2; j < s.H; j += step)
            for (int i = step / 2; i < s.W; i += step)
            {
                int k = j * s.W + i;
                if (s.Solid[k] != 0) continue;
                double u = snapV.CU[k], v = snapV.CV[k];
                double m = Math.Sqrt(u * u + v * v);
                if (m < 0.02) continue;
                double x0 = (i + 0.5) * s.Cell, y0 = (j + 0.5) * s.Cell;
                if (!IsFluidPoint(s, x0, y0)) continue;
                double dx = u / m, dy = v / m;
                double want = Math.Clamp(m * vscale, 3.5, maxLen);
                double L = want;
                // обрезаем длину до последней безопасности (шаг 0.3 ячейки)
                double cut = Math.Max(1.0, 0.3 * s.Cell);
                while (L > 3.5 && !ArrowFits(s, x0, y0, dx, dy, L)) L -= cut;
                if (L < 3.5 || !ArrowFits(s, x0, y0, dx, dy, L)) continue;
                double ex = x0 + dx * L, ey = y0 + dy * L;
                double hl = Math.Clamp(L * 0.45, 2.5, 8), hw = hl * 0.42;
                var gg = new GeometryGroup();
                gg.Children.Add(new LineGeometry(new Point(x0, y0),
                    new Point(ex - dx * hl * 0.7, ey - dy * hl * 0.7)));
                var head = new StreamGeometry();
                using (var ctx = head.Open())
                {
                    ctx.BeginFigure(new Point(ex, ey), true, true);
                    ctx.LineTo(new Point(ex - dx * hl - dy * hw, ey - dy * hl + dx * hw), true, false);
                    ctx.LineTo(new Point(ex - dx * hl + dy * hw, ey - dy * hl - dx * hw), true, false);
                }
                gg.Children.Add(head);
                vecDraw.Children.Add(new GeometryDrawing { Geometry = gg, Pen = pen, Brush = Brushes.White });
            }
        if (vecLayer is not null) vecLayer.Source = new DrawingImage(vecDraw);
    }
    void ZoomIn_Click(object s, RoutedEventArgs e) => ZoomBy(1.25);
    void ZoomOut_Click(object s, RoutedEventArgs e) => ZoomBy(1 / 1.25);

    void ZoomBy(double f)
    {
        // приближение к центру видимой области
        var c = new Point(View.ActualWidth / 2, View.ActualHeight / 2);
        panX = c.X - (c.X - panX) * f; panY = c.Y - (c.Y - panY) * f;
        zoom = Math.Clamp(zoom * f, 0.2, 8);
        ApplyTransform();
    }

    void ZoomFit_Click(object s, RoutedEventArgs e)
    {
        zoom = 1.0; panX = 0; panY = 0;
        ApplyTransform();
    }

    /// <summary>Явный индикатор: идёт динамика или стационарное состояние рассчитано.</summary>
    void SetModeBadge(bool isSteady, string? label = null)
    {
        // B11: режим — единственный источник вида бейджа. В конструкторе никакая другая
        // надпись («ГОТОВО К РАСЧЁТУ» и т.п.) не имеет права переписать режим.
        if (uiMode == UiMode.Constructor) { ApplyUiMode(); return; }
        if (label is not null)
        {
            ModeBadge.Text = "◌ " + label;
            ModeBadge.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xD4, 0x79));
            ModeBadgeBg.Background = new SolidColorBrush(Color.FromRgb(0x4A, 0x3A, 0x1A));
            return;
        }
        if (isSteady)
        {
            ModeBadge.Text = "● СТАЦИОНАРНОЕ СОСТОЯНИЕ";
            ModeBadge.Foreground = new SolidColorBrush(Color.FromRgb(0x7C, 0xEF, 0xA8));
            ModeBadgeBg.Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x4A, 0x2E));
        }
        else
        {
            ModeBadge.Text = "◌ ДИНАМИКА · расчёт…";
            ModeBadge.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xD4, 0x79));
            ModeBadgeBg.Background = new SolidColorBrush(Color.FromRgb(0x4A, 0x3A, 0x1A));
        }
    }

    void OnFrame(object? sender, EventArgs e)
    {
        if (!running || solver is null || fieldBmp is null) return;
        var s = solver;

        // фоновый шаг решателя: пока считается, UI рисует последний опубликованный снимок
        if (!stepping)
        {
            stepping = true;
            int gen = solverGen;
            double dtFrame = DT * timeScale;
            _ = Task.Run(() =>
            {
                try { lock (stepGate) { s.StepAdaptive(dtFrame, 24); } }
                catch (Exception ex)
                {
                    try { File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sfdb1_error.log"), $"{DateTime.Now:HH:mm:ss} {ex}\n"); } catch { }
                    Dispatcher.BeginInvoke(() =>
                    {
                        running = false; StartBtn.Content = "▶ ПУСК";
                        SetModeBadge(false, "ОШИБКА РАСЧЁТА — остановлен");
                        Status.Foreground = Brushes.Orange;
                        Status.Text = "Расчёт остановлен: " + ex.Message;
                    });
                }
                finally { if (gen == solverGen) stepping = false; }
            });
        }
        var snap = System.Threading.Volatile.Read(ref s.Snap);
        if (snap is null) return;   // первый шаг ещё не завершён — рисовать нечего
        frame++;
        var bmp = fieldBmp;
        int BW = bmp.PixelWidth, BH = bmp.PixelHeight; // W*SS × H*SS
        int W = s.W, H = s.H;
        byte[] px = new byte[BW * BH * 3];

        // диапазоны скаляров по ячейкам (B1: nOpen увеличивается РОВНО один раз на ячейку)
        double vmax = 0, pmin = 1e9, pmax = -1e9, cmax = 1e-9, sumU = 0, sumP = 0;
        double tmin = 1e9, tmax = -1e9, rmin = 1e9, rmax = -1e9;
        int nOpen = 0;
        var magBuf = new double[W * H];
        for (int k = 0; k < W * H; k++)
        {
            if (s.Solid[k] != 0) continue;
            double mag = Math.Sqrt((double)snap.CU[k] * snap.CU[k] + snap.CV[k] * snap.CV[k]);
            magBuf[nOpen] = mag;
            if (snap.P[k] < pmin) pmin = snap.P[k];
            if (snap.P[k] > pmax) pmax = snap.P[k];
            if (snap.Rho[k] < rmin) rmin = snap.Rho[k];
            if (snap.Rho[k] > rmax) rmax = snap.Rho[k];
            if (snap.T[k] < tmin) tmin = snap.T[k];
            if (snap.T[k] > tmax) tmax = snap.T[k];
            double c = snap.F[compSel][k];
            if (c > cmax) cmax = c;
            sumU += mag; sumP += snap.P[k]; nOpen++;
        }
        if (nOpen == 0) return;
        // нормировка скорости по 98.5-му перцентилю: узкое горло становится красным,
        // единичные выбросы на гранях портов не «съедают» цветовую шкалу
        Array.Sort(magBuf, 0, nOpen);
        vmax = magBuf[Math.Min(nOpen - 1, (int)(nOpen * 0.985))];
        double pspan = Math.Max(1e-9, pmax - pmin);
        double tspan = Math.Max(1e-9, tmax - tmin);
        // шкала давления: авто по полю или заданный пользователем диапазон в ати (−1…500)
        double pMinAti = Components.KPaToAti(pmin / 1000), pMaxAti = Components.KPaToAti(pmax / 1000);
        if (PScaleAuto.IsChecked != true &&
            double.TryParse(PMinBox.Text.Trim().Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out var uMin) &&
            double.TryParse(PMaxBox.Text.Trim().Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out var uMax) &&
            uMax > uMin)
        {
            pMinAti = Math.Clamp(uMin, -1, 500);
            pMaxAti = Math.Clamp(uMax, -1, 500);
        }
        double pScaleSpan = Math.Max(1e-9, pMaxAti - pMinAti);

        // стационарность: относительное изменение суммарной скорости за шаг
        double rel = prevSumU >= 0 ? Math.Abs(sumU - prevSumU) / Math.Max(1e-9, sumU) : 1;
        prevSumU = sumU;
        if (!steady && rel < 2e-4) steadyFrames++; else steadyFrames = 0;
        if (!steady && steadyFrames >= 5)
        {
            steady = true;
            // фиксируем нормировку — цветовая карта перестаёт мерцать
            fVmax = Math.Max(1e-9, vmax); fPmin = pmin; fPspan = pspan;
            fCmax = Math.Max(0.05, cmax); fTmin = tmin; fTspan = tspan;
            Status.Text = ""; Status.Foreground = Brushes.LightGreen;
            Status.Text = "Стационарное состояние — карта зафиксирована";
            SetModeBadge(true);
        }
        // нормировка: до стационара — скользящая (по кадру), после — зафиксированная
        double nvmax = steady ? fVmax : Math.Max(1e-9, vmax);
        double npmin = steady ? fPmin : pmin;
        double npspan = steady ? fPspan : pspan;
        double ncmax = steady ? fCmax : Math.Max(0.05, cmax);
        double ntmin = steady ? fTmin : tmin;
        double ntspan = steady ? fTspan : tspan;
        lastVmax = nvmax;

        // заливка: билинейная интерполяция скаляра на каждый пиксель битмапа
        Func<double, double, (byte r, byte g, byte b)> sample;
        switch (mode)
        {
            case ViewMode.Pressure:
                if (PScaleAuto.IsChecked == true)
                    sample = (fx, fy) => ColorMap((Bilin(snap.P, fx, fy, W, H) - npmin) / npspan);
                else
                    sample = (fx, fy) => ColorMap((Components.KPaToAti(Bilin(snap.P, fx, fy, W, H) / 1000) - pMinAti) / pScaleSpan);
                break;
            case ViewMode.Component:
                {
                    var fc = snap.F[compSel];
                    sample = (fx, fy) => ColorMap(Math.Min(1, Math.Max(0, Bilin(fc, fx, fy, W, H)) / ncmax));
                    break;
                }
            case ViewMode.Temperature:
                sample = (fx, fy) => ColorMap((Bilin(snap.T, fx, fy, W, H) - ntmin) / ntspan); break;
            default:
                sample = (fx, fy) =>
                {
                    double u = Bilin(snap.CU, fx, fy, W, H), v = Bilin(snap.CV, fx, fy, W, H);
                    return ColorMap(Math.Sqrt(u * u + v * v) / nvmax);
                };
                break;
        }
        for (int bj = 0; bj < BH; bj++)
        {
            double fy = (bj + 0.5) / SS - 0.5;
            int o = bj * BW * 3;
            for (int bi = 0; bi < BW; bi++)
            {
                int k = (bj / SS) * W + (bi / SS);   // ячейка для проверки стенки
                if (s.Solid[k] != 0)
                {
                    px[o] = 26; px[o + 1] = 19; px[o + 2] = 16; o += 3; continue;
                }
                double fx = (bi + 0.5) / SS - 0.5;
                var (r, g, b) = sample(Math.Max(0, Math.Min(W - 1.001, fx)), Math.Max(0, Math.Min(H - 1.001, fy)));
                px[o] = b; px[o + 1] = g; px[o + 2] = r; o += 3;
            }
        }

        // векторы скорости — векторный оверлей (сглаженные стрелки WPF), обновление через кадр
        if (VectorsOn.IsChecked == true)
        {
            if (frame % 2 == 0) UpdateVectors();
        }
        else if (vecDraw.Children.Count > 0) vecDraw.Children.Clear();
        bmp.WritePixels(new Int32Rect(0, 0, BW, BH), px, BW * 3, 0);

        // частицы — точки 2×2 (B2: из снимка-массива, не из живого списка)
        if (ParticlesOn.IsChecked == true)
        {
            const int step = 2; // шаг отрисовки частиц (раньше задавался слайдером «Плотность»)
            var buf = new byte[] { 250, 250, 252, 250, 250, 252, 250, 250, 252, 250, 250, 252 };
            var parts = snap.Particles;
            for (int i = 0; i < parts.Length; i += step)
            {
                var (x, y) = parts[i];
                int ci = (int)((x - s.OriginX) / s.Cell), cj = (int)((y - s.OriginY) / s.Cell);
                if (ci < 1 || cj < 1 || ci >= W - 1 || cj >= H - 1) continue;
                int b0 = ci * SS, b1 = cj * SS;
                if (b0 + 2 >= BW || b1 + 2 >= BH) continue;
                bmp.WritePixels(new Int32Rect(b0, b1, 2, 2), buf, 6, 0);
            }
        }

        // легенда (давление — в ати, избыточных атмосферах)
        LegendMin.Text = mode switch
        {
            ViewMode.Pressure => (PScaleAuto.IsChecked == true ? Components.KPaToAti(npmin / 1000) : pMinAti)
                .ToString("F4", CultureInfo.InvariantCulture),
            ViewMode.Temperature => ntmin.ToString("F1", CultureInfo.InvariantCulture),
            _ => "0",
        };
        LegendMax.Text = mode switch
        {
            ViewMode.Pressure => (PScaleAuto.IsChecked == true ? Components.KPaToAti((npmin + npspan) / 1000) : pMaxAti)
                .ToString("F4", CultureInfo.InvariantCulture),
            ViewMode.Temperature => (ntmin + ntspan).ToString("F1", CultureInfo.InvariantCulture),
            ViewMode.Component => ncmax.ToString("F2", CultureInfo.InvariantCulture),
            _ => nvmax.ToString("F2", CultureInfo.InvariantCulture),
        };

        // графики: каждые 5 кадров — средняя |U| и среднее p
        if (frame % 5 == 0)
        {
            histU.Add((float)(sumU / nOpen));
            histP.Add((float)(sumP / nOpen));
            if (histU.Count > 160) { histU.RemoveAt(0); histP.RemoveAt(0); }
            DrawGraph();
            LegendU.Text = $"— |U| средняя: {histU[^1]:F2} м/с";
            LegendP.Text = $"— p среднее: {Components.KPaToAti(histP[^1] / 1000):F4} ати";
            RhoLab.Text = $"ρ: {rmin:F3}…{rmax:F3} кг/м³ · c ≥ {snap.MinSoundSpeed:F0} м/с · Ma ≤ {snap.MaxMach:F3}";
            double advRate = snap.RequestedTime > 1e-12 ? snap.AdvancedTime / snap.RequestedTime : 1.0;
            string tb = advRate > 0.999
                ? $" t = {snap.SimTime:F2} с · ×{timeScale:F2}"
                : $" t = {snap.SimTime:F2} с · ×{(timeScale * advRate):F2} (запрошено ×{timeScale:F2}, пройдено {100 * advRate:F1}%)";
            // B8: маркер перезапуска живёт в TimeBar — Status перезаписывается сообщением о стационаре
            TimeBar.Text = restartNote.Length > 0 ? tb + " · " + restartNote : tb;
        }
    }

    /// <summary>Билинейная выборка ячейкового поля по дробным координатам.</summary>
    double Bilin(float[] f, double fx, double fy, int W, int H)
    {
        int i0 = Math.Clamp((int)Math.Floor(fx), 0, W - 1), j0 = Math.Clamp((int)Math.Floor(fy), 0, H - 1);
        int i1 = Math.Min(i0 + 1, W - 1), j1 = Math.Min(j0 + 1, H - 1);
        double sx = fx - i0, sy = fy - j0;
        return (f[j0 * W + i0] * (1 - sx) + f[j0 * W + i1] * sx) * (1 - sy)
             + (f[j1 * W + i0] * (1 - sx) + f[j1 * W + i1] * sx) * sy;
    }

    void DrawGraph()
    {
        GraphCanvas.Children.Clear();
        double w = GraphCanvas.ActualWidth - 8, h = GraphCanvas.ActualHeight - 8;
        if (w < 40 || h < 20) return;
        DrawSeries(histU, Brushes.DodgerBlue, w, h);
        DrawSeries(histP, Brushes.Orange, w, h, overlay: true);
    }

    void DrawSeries(List<float> hist, Brush brush, double w, double h, bool overlay = false)
    {
        if (hist.Count < 2) return;
        double mn = hist.Min(), mx = hist.Max(), span = Math.Max(1e-9, mx - mn);
        var pl = new Polyline { Stroke = brush, StrokeThickness = 1.4 };
        var pts = new PointCollection();
        for (int i = 0; i < hist.Count; i++)
        {
            double x = 4 + w * i / (hist.Count - 1);
            double y = 4 + h - h * (hist[i] - mn) / span;
            pts.Add(new Point(x, y));
        }
        pl.Points = pts;
        GraphCanvas.Children.Add(pl);
    }

    // ---------- Отчёт (PDF) ----------

    void Report_Click(object s, RoutedEventArgs e)
    {
        if (solver is null || fieldBmp is null) { Status.Text = "Сначала запустите расчёт (ПУСК)"; return; }

        var dlg = new SaveFileDialog { Filter = "Отчёт PDF (*.pdf)|*.pdf", FileName = "отчет-SFDB.pdf" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            lock (stepGate)   // B6: отчёт собирается между шагами, а не из полей во время записи
            {
            // JPEG из текущего поля
            var enc = new JpegBitmapEncoder { QualityLevel = 85 };
            enc.Frames.Add(BitmapFrame.Create(fieldBmp));
            using var ms = new MemoryStream();
            enc.Save(ms);
            byte[] jpeg = ms.ToArray();

            var sol = solver;
            double pmin = 1e9f, pmax = -1e9f, vmax = 0, sumU = 0, tmin = 1e9f, tmax = -1e9f;
            double rmin = 1e9f, rmax = -1e9f;
            var sumF = new double[Components.Count]; int n = 0;
            for (int k = 0; k < sol.W * sol.H; k++)
            {
                if (sol.Solid[k] != 0) continue;
                double mag = Math.Sqrt((double)sol.CU[k] * sol.CU[k] + sol.CV[k] * sol.CV[k]);
                if (mag > vmax) vmax = mag;
                if (sol.P[k] < pmin) pmin = sol.P[k];
                if (sol.P[k] > pmax) pmax = sol.P[k];
                if (sol.T[k] < tmin) tmin = sol.T[k];
                if (sol.T[k] > tmax) tmax = sol.T[k];
                if (sol.Rho[k] < rmin) rmin = sol.Rho[k];
                if (sol.Rho[k] > rmax) rmax = sol.Rho[k];
                sumU += mag;
                for (int c = 0; c < Components.Count; c++) sumF[c] += sol.F[c][k];
                n++;
            }
            var lines = new List<string>
            {
                $"Дата: {DateTime.Now:dd.MM.yyyy HH:mm}",
                $"Контур: {(sketch.IsClosed() ? "замкнут" : "НЕ замкнут")}, линий: {sketch.Lines.Count}, зон: {sketch.Zones.Count}",
                $"Сетка: {sol.W}x{sol.H} ячеек, размер ячейки: {sol.Cell} px",
                $"Область расчёта: {n} ячеек",
                $"Скорость: средняя {(sumU / n):F2} м/с, максимальная {vmax:F2} м/с",
                $"Давление: от {Components.KPaToAti(pmin / 1000):F4} до {Components.KPaToAti(pmax / 1000):F4} ати (избыточное); время расчёта: {sol.SimTime:F3} с",
                $"Плотность смеси (по компонентам, EOS): от {rmin:F3} до {rmax:F3} кг/м³; глубина канала H = 0,1 м",
                $"Скорость звука ≥ {sol.MinSoundSpeed:F0} м/с; число Маха ≤ {sol.MaxMach:F3}" + (sol.MaxMach > 0.3 ? " — сжимаемость существенна, модель низкого Маха приближённа" : " — низкий Мах"),
                $"Температура: от {tmin:F1} до {tmax:F1} °C; теплообмен через стенки: {sol.WallHeatWatts:F1} Вт (глубина H = 0,1 м); стенки по умолчанию h = 0,1 Вт/(м²·К), T = 20 °C; внутренние стенки — 4 мм стали по балансу",
                $"Баланс массы: относительная невязка {sol.MassImbalance:E2} · макс. дивергенция {sol.MaxDivergence:E2} кг/(с·м) · итераций давления {sol.PressureIterations} (предел {sol.MaxPressureIter}) · дефицит времени {sol.TimeDeficit:E3} с",
                $"Средний состав смеси: " + string.Join(", ",
                    Enumerable.Range(0, Components.Count)
                        .Select(c => c == Components.MechIndex
                            ? $"мехприм. {(sumF[c] / n) * 1e6:F0} ppm"
                            : $"{Components.All[c].Name} {(sumF[c] / n) * 100:F1}%")
                        .Where(s => !s.EndsWith(" 0.0%") && !s.Contains(" 0 ppm"))),
                $"Отображение: {mode switch { ViewMode.Pressure => "давление", ViewMode.Component => "компонент: " + Components.All[compSel].Name, ViewMode.Temperature => "температура", _ => "скорость" }}" +
                (VectorsOn.IsChecked == true ? ", векторы скорости" : ""),
                $"Частиц-мехпримесей: {sol.Particles.Count}",
                "",
                "ПОРТЫ (краевые условия; направление — по знаку перепада давления):",
            };
            for (int zi = 0; zi < sketch.Zones.Count; zi++)
            {
                var z = sketch.Zones[zi];
                var zs = zi < sol.ZoneSpecs.Count ? sol.ZoneSpecs[zi] : null;
                double q = zs is not null ? sol.ZoneFlow(zs) : 0;
                double msign = zs is not null ? sol.ZoneSignedMassFlow(zs) : 0;    // кг/(с·м)
                double mdotH = Math.Abs(msign) * 0.1;                              // кг/с при глубине H = 0,1 м
                lines.Add($"ПОРТ{(z.IsOpen ? "" : " (закрыт)")} ({Math.Min(z.X1, z.X2):F0};{Math.Min(z.Y1, z.Y2):F0})-({Math.Max(z.X1, z.X2):F0};{Math.Max(z.Y1, z.Y2):F0}): " +
                    $"P={Components.KPaToAti(z.Pressure):F4} ати, T={z.Temperature:F1} °C, состав: {z.Comp}; " +
                    $"расход: {q * 1000:F3} л/с ({q * 3600:F1} м³/ч), {mdotH:F3} кг/с — {(msign >= 0 ? "втекает" : "вытекает")}");
            }

            PdfReport.Write(dlg.FileName, "SFDB_1 — отчёт о расчёте течения", lines, jpeg, sol.W, sol.H);
            Status.Text = ""; Status.Foreground = Brushes.LightGreen;
            Status.Text = $"Отчёт: {System.IO.Path.GetFileName(dlg.FileName)}";
            }
        }
        catch (Exception ex) { Status.Text = "Ошибка отчёта: " + ex.Message; }
    }

    void Clear_Click(object s, RoutedEventArgs e)
    {
        if (!EnterConstructorIfAllowed()) return;
        running = false; StartBtn.Content = "▶ ПУСК";
        uiMode = UiMode.Constructor;
        foreach (var v in lineViews.Values) Scene.Children.Remove(v);
        foreach (var v in zoneViews.Values) Scene.Children.Remove(v);
        foreach (var v in gateViews.Values) Scene.Children.Remove(v);
        foreach (var v in segmentViews.Values) Scene.Children.Remove(v);
        lineViews.Clear(); zoneViews.Clear(); gateViews.Clear(); segmentViews.Clear();
        sketch.ClearAll();
        ClearNodeEdit();
        splinePoints = null; bezierPoints = null;
        vecDraw.Children.Clear();
        if (fieldImage is not null) { Scene.Children.Remove(fieldImage); fieldImage = null; }
        if (rubberLine is not null) { Scene.Children.Remove(rubberLine); rubberLine = null; }
        rubberLine = null; pending = null; solverGen++; stepping = false; solver = null; fieldBmp = null;
        Status.Text = "";
        UpdateContourChip();
        ApplyUiMode();   // B11: после очистки — бейдж и метки соответствуют пустому эскизу
    }
}

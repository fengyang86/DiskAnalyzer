using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using DiskAnalyzer.Models;
using DiskAnalyzer.Localization;

namespace DiskAnalyzer.Controls;

/// <summary>
/// Squarified treemap drawn as a "deep space console" HUD panel.
///   • tiles are coloured by file-type family (directories use a calm blue family)
///   • header strip: back pill, breadcrumb, total size, share of root, item count
///   • click a directory tile to drill in; click the back pill (or anywhere in the
///     header) to go up; Backspace / Escape / Up also go up while focused
///   • hover highlights a tile and shows a bottom HUD info bar (name · size · share · path)
/// The control is self-contained and keeps the Root / Tick StyledProperties so the
/// shell can bind to MainWindowViewModel and keep the live 200 ms re-render working.
/// </summary>
public sealed class TreemapControl : Control
{
    public static readonly StyledProperty<FileSystemNode?> RootProperty =
        AvaloniaProperty.Register<TreemapControl, FileSystemNode?>(nameof(Root));

    // Bumped by the VM each UI tick; forces a live re-render during scanning.
    public static readonly StyledProperty<int> TickProperty =
        AvaloniaProperty.Register<TreemapControl, int>(nameof(Tick));

    public FileSystemNode? Root
    {
        get => GetValue(RootProperty);
        set => SetValue(RootProperty, value);
    }

    public int Tick
    {
        get => GetValue(TickProperty);
        set => SetValue(TickProperty, value);
    }

    // ───────────────────────────── geometry ─────────────────────────────

    private const double HeaderHeight = 44;
    private const int CategoryCount = 8;
    private const int VariantCount = 5; // variants -1 … +1; index 2 is the base colour (legend dots)

    private const int CatDir = 0;
    private const int CatImage = 1;
    private const int CatVideo = 2;
    private const int CatAudio = 3;
    private const int CatArchive = 4;
    private const int CatCode = 5;
    private const int CatDoc = 6;
    private const int CatOther = 7;

    private static readonly CultureInfo Culture = CultureInfo.CurrentCulture;
    private static readonly string[] SizeUnits = { "B", "KB", "MB", "GB", "TB", "PB" };

    // Same default font family as the XAML shell (Inter / system fallback).
    private static readonly Typeface RegularFace = new(FontFamily.Default, FontStyle.Normal, FontWeight.Normal);
    private static readonly Typeface SemiBoldFace = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

    // ───────────────────────────── palette ──────────────────────────────
    // Base colours (variant index 2) are duplicated as legend dots in Views/TreemapView.axaml.
    // (base hue, base saturation, base lightness, hue spread, lightness spread)
    private static readonly (double H, double S, double L, double HueSpread, double LightSpread)[] Palette =
    {
        (212, 0.50, 0.400, 12, 0.055), // 目录   — calm blue family  #336399
        (264, 0.48, 0.550, 5, 0.035),  // 图像   — violet            #7F49D0
        (338, 0.55, 0.520, 5, 0.035),  // 视频   — rose              #CE3C71
        (36, 0.62, 0.500, 4, 0.040),   // 音频   — amber             #CF8F30
        (86, 0.38, 0.420, 4, 0.035),   // 压缩包 — olive             #709442
        (156, 0.48, 0.480, 4, 0.035),  // 代码   — emerald           #40B586
        (206, 0.30, 0.680, 3, 0.030),  // 文档   — ice / paper       #79B4E1
        (220, 0.10, 0.400, 3, 0.020),  // 其他   — slate (含 exe/msi/dll/sys) #5C6370
    };

    // True when the tile colour is bright enough to need dark text.
    private static readonly bool[] DarkText = { false, false, false, true, true, true, true, false };
    private static readonly IBrush[,] TileBrushes = new IBrush[CategoryCount, VariantCount];

    // ───────────────────────────── brushes ──────────────────────────────

    private static readonly LinearGradientBrush BodyBackdropBrush = MakeVerticalGradient(
        (Color.FromRgb(0x0A, 0x10, 0x1C), 0.0),
        (Color.FromRgb(0x08, 0x0D, 0x17), 1.0));

    // Header / HUD chrome
    private static readonly IBrush HeaderBgBrush = Solid(0x0C, 0x15, 0x25);
    private static readonly IPen HeaderBorderPen = new Pen(Solid(0x1B, 0x2A, 0x44), 1);
    private static readonly IBrush PathPrimaryBrush = Solid(0xEA, 0xF1, 0xFC);
    private static readonly IBrush PathSecondaryBrush = Solid(0x93, 0xA6, 0xC4);
    private static readonly IBrush PathSepBrush = Solid(0x5D, 0x6E, 0x8E);
    private static readonly IBrush StatStrongBrush = Solid(0xEA, 0xF1, 0xFC);
    private static readonly IBrush StatSecondaryBrush = Solid(0x9D, 0xAE, 0xC9);
    private static readonly IBrush StatMutedBrush = Solid(0x78, 0x8A, 0xA8);
    private static readonly IBrush StatDotBrush = Solid(0x56, 0x6A, 0x8A);
    private static readonly IPen StatDividerPen = new Pen(Solid(0x2A, 0x3A, 0x56), 1);

    // Back pill
    private static readonly IBrush BackPillBrush = Solid(0x13, 0x27, 0x3C);
    private static readonly IBrush BackPillHoverBrush = Solid(0x1E, 0x3A, 0x55);
    private static readonly IPen BackPillBorderPen = new Pen(Solid(0x24, 0x4A, 0x66), 1);
    private static readonly IPen BackPillHoverBorderPen = new Pen(Solid(0x3C, 0x86, 0xA8), 1);
    private static readonly IBrush BackPillTextBrush = Solid(0x67, 0xE8, 0xF9);
    private static readonly IPen BackPillArrowPen = new Pen(Solid(0x67, 0xE8, 0xF9), 1.6, null, PenLineCap.Round, PenLineJoin.Round);

    // Tiles
    private static readonly IBrush LightTextBrush = Solid(0xF7, 0xFB, 0xFF);
    private static readonly IBrush LightSubTextBrush = Solid(0xD9, 0xE6, 0xF7);
    private static readonly IBrush DarkTextBrush = Solid(0x08, 0x11, 0x1E);
    private static readonly IBrush DarkSubTextBrush = Argb(0xB8, 0x08, 0x11, 0x1E);
    private static readonly IPen LightEdgePen = new Pen(Argb(0x26, 0xFF, 0xFF, 0xFF), 1);
    private static readonly IPen DarkEdgePen = new Pen(Argb(0x2E, 0x00, 0x00, 0x00), 1);
    private static readonly IBrush HoverOverlayBrush = Argb(0x30, 0xFF, 0xFF, 0xFF);
    private static readonly IPen HoverGlowPen = new Pen(Argb(0x4D, 0x22, 0xD3, 0xEE), 5, null, PenLineCap.Round, PenLineJoin.Round);
    private static readonly IPen HoverOutlinePen = new Pen(Solid(0x22, 0xD3, 0xEE), 2);
    private static readonly LinearGradientBrush SheenBrush = MakeVerticalGradient(
        (Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF), 0.0),
        (Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.5));
    private static readonly LinearGradientBrush ScrimBrush = MakeVerticalGradient(
        (Color.FromArgb(0x00, 0x04, 0x08, 0x12), 0.45),
        (Color.FromArgb(0x66, 0x04, 0x08, 0x12), 1.0));

    // Drill-in chevron on directory tiles
    private static readonly IPen LightChevronPen = new Pen(Argb(0xCC, 0xF7, 0xFB, 0xFF), 1.6, null, PenLineCap.Round, PenLineJoin.Round);
    private static readonly IPen DarkChevronPen = new Pen(Argb(0xB0, 0x08, 0x11, 0x1E), 1.6, null, PenLineCap.Round, PenLineJoin.Round);

    // Hover info bar
    private static readonly IBrush HoverBarBgBrush = Argb(0xF0, 0x0C, 0x16, 0x28);
    private static readonly IPen HoverBarBorderPen = new Pen(Solid(0x2E, 0x46, 0x66), 1);
    private static readonly IBrush HoverNameBrush = Solid(0xF2, 0xF7, 0xFF);
    private static readonly IBrush HoverMetaBrush = Solid(0x9D, 0xAE, 0xC9);
    private static readonly IBrush HoverPathBrush = Solid(0x7E, 0x90, 0xAE);

    // Empty states
    private static readonly IBrush EmptyTitleBrush = Solid(0xD7, 0xE3, 0xF5);
    private static readonly IBrush EmptyHintBrush = Solid(0x7C, 0x8F, 0xAF);
    private static readonly IPen RadarOuterPen = new Pen(Argb(0x33, 0x22, 0xD3, 0xEE), 1.2);
    private static readonly IPen RadarMidPen = new Pen(Argb(0x40, 0x22, 0xD3, 0xEE), 1.2);
    private static readonly IPen RadarInnerPen = new Pen(Argb(0x55, 0x22, 0xD3, 0xEE), 1.2);
    private static readonly IPen RadarGridPen = new Pen(Argb(0x1F, 0x9D, 0xAE, 0xC9), 1);
    private static readonly IPen RadarSweepPen = new Pen(Argb(0xE6, 0x22, 0xD3, 0xEE), 1.6, null, PenLineCap.Round, PenLineJoin.Round);
    private static readonly IPen RadarSweepTailPen = new Pen(Argb(0x55, 0x22, 0xD3, 0xEE), 1.4, null, PenLineCap.Round, PenLineJoin.Round);
    private static readonly IBrush RadarBlipBrush = Solid(0x67, 0xE8, 0xF9);
    private static readonly IBrush RadarBlipVioletBrush = Solid(0x9C, 0x8C, 0xFF);
    private static readonly IBrush NoChildPlateBrush = Solid(0x0E, 0x16, 0x26);
    private static readonly IPen NoChildPlatePen = new Pen(Solid(0x22, 0x30, 0x4A), 1);
    private static readonly IBrush NoChildGlyphBlueBrush = Solid(0x33, 0x63, 0x99);
    private static readonly IBrush NoChildGlyphVioletBrush = Solid(0x7F, 0x49, 0xD0);
    private static readonly IBrush NoChildGlyphCyanBrush = Solid(0x22, 0xD3, 0xEE);

    // Cursors are reused so pointer moves do not allocate.
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);

    // ───────────────────────────── state ────────────────────────────────

    private readonly List<FileSystemNode> _items = new();
    private readonly List<TileHit> _hitMap = new();
    private readonly Dictionary<FileSystemNode, int> _categoryCache = new();
    private readonly List<string> _segments = new();
    private readonly List<FormattedText> _segmentTexts = new();

    private FileSystemNode? _current;
    private FileSystemNode? _hoverNode;
    private bool _hoverFound;
    private Rect _backRect;
    private bool _backHover;
    private bool _handCursor;

    private readonly struct TileHit
    {
        public TileHit(FileSystemNode node, Rect slot)
        {
            Node = node;
            Slot = slot;
        }

        public FileSystemNode Node { get; }
        public Rect Slot { get; }
    }

    static TreemapControl()
    {
        AffectsRender<TreemapControl>(RootProperty, TickProperty);
        BuildPalette();
    }

    public TreemapControl()
    {
        ClipToBounds = true;
        Focusable = true;
    }

    // ───────────────────────────── properties / input ──────────────────

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == RootProperty)
        {
            _current = Root;
            _categoryCache.Clear();
            ClearHoverState();
            SetHandCursor(false);
            InvalidateVisual();
        }
        else if (change.Property == TickProperty)
        {
            // The analysis tree can be mutated in place (e.g. a folder is recycled on the
            // Analyze page): the drilled-into node may no longer be attached. Step back
            // to the root instead of rendering a detached (stale) subtree.
            if (Root is null)
            {
                _current = null;
                ClearHoverState();
            }
            else
            {
                if (!IsInCurrentTree(_current))
                {
                    _current = Root;
                    ClearHoverState();
                    SetHandCursor(false);
                }
                else if (_hoverNode is not null && !IsInCurrentTree(_hoverNode))
                {
                    ClearHoverState();
                }
            }
        }
    }

    /// <summary>True when <paramref name="node"/> is still reachable from Root through live Children links.</summary>
    private bool IsInCurrentTree(FileSystemNode? node)
    {
        if (node is null || Root is null) return false;
        var n = node;
        while (n.Parent is not null)
        {
            if (!n.Parent.Children.Contains(n)) return false;
            n = n.Parent;
        }
        return ReferenceEquals(n, Root);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        Focus();
        var pt = e.GetPosition(this);

        if (pt.Y < HeaderHeight)
        {
            // Anywhere in the header strip (and notably the back pill) goes up one level.
            if (_current?.Parent is not null)
            {
                GoUp();
                e.Handled = true;
            }
            return;
        }

        if (TryHit(pt, out var node) && node.IsDirectory && node.Children.Count > 0)
        {
            _current = node;
            ClearHoverState();
            SetHandCursor(false);
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pt = e.GetPosition(this);

        var backHover = pt.Y < HeaderHeight && _current?.Parent is not null && _backRect.Contains(pt);
        FileSystemNode? hit = null;
        if (pt.Y >= HeaderHeight && TryHit(pt, out var node)) hit = node;

        var hand = backHover || (hit is { IsDirectory: true } && hit.Children.Count > 0);
        if (ReferenceEquals(hit, _hoverNode) && backHover == _backHover && hand == _handCursor) return;

        _hoverNode = hit;
        _backHover = backHover;
        SetHandCursor(hand);
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoverNode is null && !_backHover && !_hoverFound) return;
        ClearHoverState();
        SetHandCursor(false);
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_current?.Parent is null) return;
        if (e.Key is Key.Back or Key.Escape or Key.Up)
        {
            GoUp();
            e.Handled = true;
        }
    }

    private void GoUp()
    {
        var parent = _current?.Parent;
        if (parent is null) return;
        _current = parent;
        ClearHoverState();
        SetHandCursor(false);
        InvalidateVisual();
    }

    private void ClearHoverState()
    {
        _hoverNode = null;
        _hoverFound = false;
        _backHover = false;
    }

    private void SetHandCursor(bool hand)
    {
        if (_handCursor == hand) return;
        _handCursor = hand;
        Cursor = hand ? HandCursor : ArrowCursor;
    }

    private bool TryHit(Point pt, out FileSystemNode node)
    {
        var hits = _hitMap;
        for (var i = hits.Count - 1; i >= 0; i--)
        {
            if (hits[i].Slot.Contains(pt))
            {
                node = hits[i].Node;
                return true;
            }
        }
        node = null!;
        return false;
    }

    // ───────────────────────────── render ───────────────────────────────

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (!(bounds.Width > 1) || !(bounds.Height > 1)) return;

        _hitMap.Clear();
        _hoverFound = false;

        context.FillRectangle(BodyBackdropBrush, bounds);

        var node = _current ?? Root;
        if (node is null)
        {
            _backRect = default;
            DrawEmptyState(context, bounds);
            return;
        }
        if (node.Size <= 0)
        {
            // Completed analysis of an empty / zero-byte-only folder: show the header and the
            // "no expandable children" state instead of the "waiting for analysis" prompt.
            DrawHeader(context, bounds, node, 0);
            var top = HeaderHeight;
            var body = bounds.Height - top;
            if (body > 6) DrawNoChildren(context, new Rect(0, top, bounds.Width, body), node);
            return;
        }

        _items.Clear();
        var children = node.Children;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child.Size > 0) _items.Add(child);
        }
        if (_items.Count > 1) _items.Sort(static (a, b) => b.Size.CompareTo(a.Size));

        DrawHeader(context, bounds, node, _items.Count);

        var bodyTop = HeaderHeight;
        var bodyHeight = bounds.Height - bodyTop;
        if (bodyHeight <= 6) return;

        if (_items.Count == 0)
        {
            DrawNoChildren(context, new Rect(0, bodyTop, bounds.Width, bodyHeight), node);
            return;
        }

        // 8 px breathing room around the tiles, plus 1 px inset per tile → 2 px gaps.
        var area = new Rect(8, bodyTop + 8, bounds.Width - 16, bodyHeight - 16);
        if (area.Width < 4 || area.Height < 4)
            area = new Rect(1, bodyTop + 1, Math.Max(0, bounds.Width - 2), Math.Max(0, bodyHeight - 2));

        LayOut(context, _items, area);
        DrawHoverBar(context, bounds, bodyTop);
    }

    // ───────────────────────────── header strip ─────────────────────────

    private void DrawHeader(DrawingContext ctx, Rect bounds, FileSystemNode node, int visibleCount)
    {
        const double wh = HeaderHeight;
        ctx.FillRectangle(HeaderBgBrush, new Rect(0, 0, bounds.Width, wh));
        ctx.DrawLine(HeaderBorderPen, new Point(0, wh - 0.5), new Point(bounds.Width, wh - 0.5));

        var cy = wh / 2.0;
        double left = 14;

        // Back pill (only when there is a parent to go to).
        if (node.Parent is not null)
        {
            const double pillH = 26;
        var label = MakeText(Loc.T("返回上级"), 12, SemiBoldFace, BackPillTextBrush);
            var pillW = 10 + 12 + 5 + label.Width + 11;
            var pill = new Rect(12, (wh - pillH) / 2.0, pillW, pillH);
            _backRect = pill;

            ctx.FillRectangle(_backHover ? BackPillHoverBrush : BackPillBrush, pill, (float)(pillH / 2));
            ctx.DrawRectangle(_backHover ? BackPillHoverBorderPen : BackPillBorderPen, pill, (float)(pillH / 2));

            // Drawn "←" arrow (crisp at every DPI, no glyph fallback needed).
            var ax = pill.X + 10;
            var ay = pill.Y + pillH / 2.0;
            ctx.DrawLine(BackPillArrowPen, new Point(ax, ay), new Point(ax + 12, ay));
            ctx.DrawLine(BackPillArrowPen, new Point(ax, ay), new Point(ax + 4.2, ay - 4));
            ctx.DrawLine(BackPillArrowPen, new Point(ax, ay), new Point(ax + 4.2, ay + 4));

            ctx.DrawText(label, new Point(ax + 12 + 5, pill.Y + (pillH - label.Height) / 2.0));
            left = pill.Right + 12;
        }
        else
        {
            _backRect = default;
        }

        // Right-hand HUD stats: total size | share of root · item count.
        var rootNode = node;
        while (rootNode.Parent is not null) rootNode = rootNode.Parent;
        var rootTotal = rootNode.Size;
        var share = rootTotal > 0 ? (double)node.Size / rootTotal * 100.0 : 0;

        var sizeText = MakeText(SizeText(node.Size), 13, SemiBoldFace, StatStrongBrush);
        var shareText = MakeText(Loc.F("占根目录 {0:0.0}%", share), 11.5, RegularFace, StatSecondaryBrush);
        // A file root has no children to count.
        var countText = node.IsDirectory ? MakeText(Loc.F("{0} 项", visibleCount), 11.5, RegularFace, StatMutedBrush) : null;

        var showShare = bounds.Width >= 560;
        var showCount = countText is not null && bounds.Width >= 680;

        var rightW = sizeText.Width;
        if (showShare) rightW += 12 + 1 + 12 + shareText.Width;
        if (showCount) rightW += 9 + 3 + 7 + countText!.Width;

        var sx = bounds.Width - 14 - rightW;
        if (sx >= left + 8) // keep a gap between breadcrumb and stats; skip stats when too narrow
        {
            var x = sx;
            ctx.DrawText(sizeText, new Point(x, (wh - sizeText.Height) / 2.0));
            x += sizeText.Width;

            if (showShare)
            {
                x += 12;
                ctx.DrawLine(StatDividerPen, new Point(x, cy - 7), new Point(x, cy + 7));
                x += 1 + 12;
                ctx.DrawText(shareText, new Point(x, (wh - shareText.Height) / 2.0));
                x += shareText.Width;
            }

            if (showCount && countText is not null)
            {
                x += 9;
                ctx.DrawEllipse(StatDotBrush, null, new Point(x + 1.5, cy), 1.5, 1.5);
                x += 3 + 7;
                ctx.DrawText(countText, new Point(x, (wh - countText.Height) / 2.0));
            }
        }
        else
        {
            sx = left + 8; // no room for stats → breadcrumb may use the full width
        }

        var breadcrumbRight = sx - 16;
        if (breadcrumbRight - left >= 40)
            DrawBreadcrumb(ctx, node, left, wh, breadcrumbRight - left);
    }

    private void DrawBreadcrumb(DrawingContext ctx, FileSystemNode node, double x, double wh, double maxW)
    {
        _segments.Clear();
        var cur = node;
        var guard = 0;
        while (cur is not null && guard++ < 32)
        {
            var name = cur.Name;
            if (string.IsNullOrWhiteSpace(name)) name = cur.FullPath;
            if (string.IsNullOrWhiteSpace(name)) name = "—";
            _segments.Add(name);
            cur = cur.Parent;
        }
        _segments.Reverse();
        var n = _segments.Count;
        if (n == 0) return;

        _segmentTexts.Clear();
        var sepFt = MakeText("›", 11.5, RegularFace, PathSepBrush);
        var sepW = sepFt.Width + 12; // 6 px each side
        double total = 0;
        for (var i = 0; i < n; i++)
        {
            var isLast = i == n - 1;
            var ft = MakeText(
                _segments[i],
                isLast ? 12.5 : 11.5,
                isLast ? SemiBoldFace : RegularFace,
                isLast ? PathPrimaryBrush : PathSecondaryBrush);
            _segmentTexts.Add(ft);
            total += ft.Width + (i > 0 ? sepW : 0);
        }

        var first = 0;
        FormattedText? ellipsis = null;
        if (total > maxW)
        {
            ellipsis = MakeText("…", 11.5, RegularFace, PathSepBrush);
            var lead = ellipsis.Width + sepW;
            while (first < n - 1)
            {
                double w = 0;
                for (var i = first; i < n; i++) w += _segmentTexts[i].Width + (i > first ? sepW : 0);
                if (lead + w <= maxW) break;
                first++;
            }

            if (first == n - 1 && lead + _segmentTexts[first].Width > maxW)
            {
                ellipsis = null;
                if (_segmentTexts[first].Width > maxW)
                    _segmentTexts[first] = MakeText(_segments[first], 12.5, SemiBoldFace, PathPrimaryBrush, maxW, 1);
            }
        }

        var cx = x;
        if (ellipsis is not null)
        {
            ctx.DrawText(ellipsis, new Point(cx, (wh - ellipsis.Height) / 2.0));
            cx += ellipsis.Width + sepW;
        }

        for (var i = first; i < n; i++)
        {
            if (i > first)
            {
                ctx.DrawText(sepFt, new Point(cx + 6, (wh - sepFt.Height) / 2.0 - 1));
                cx += sepW;
            }
            var ft = _segmentTexts[i];
            ctx.DrawText(ft, new Point(cx, (wh - ft.Height) / 2.0));
            cx += ft.Width;
        }
    }

    // ───────────────────────────── treemap layout ───────────────────────

    private void LayOut(DrawingContext ctx, List<FileSystemNode> items, Rect area)
    {
        var n = items.Count;
        double total = 0;
        for (var i = 0; i < n; i++) total += items[i].Size;
        if (!(total > 0) || area.Width < 1 || area.Height < 1) return;

        var rect = area;
        var remaining = total;
        var start = 0;

        while (start < n && rect.Width > 0.5 && rect.Height > 0.5 && remaining > 0)
        {
            var side = Math.Min(rect.Width, rect.Height);
            var areaTotal = rect.Width * rect.Height;
            var scale = areaTotal / remaining; // px² per byte
            if (!(scale > 0) || !double.IsFinite(scale)) break;

            // Grow the row while the worst aspect ratio keeps improving.
            var end = start;
            double rowSum = 0, rowMax = 0, rowMin = double.MaxValue;
            var best = double.MaxValue;
            while (end < n)
            {
                var a = items[end].Size * scale;
                var testSum = rowSum + a;
                var testMax = Math.Max(rowMax, a);
                var testMin = Math.Min(rowMin, a);
                var ratio = WorstRatio(testSum, testMax, testMin, side);
                if (end > start && ratio > best) break;
                best = ratio;
                rowSum = testSum;
                rowMax = testMax;
                rowMin = testMin;
                end++;
            }
            if (end <= start) end = start + 1;

            double rowBytes = 0;
            for (var i = start; i < end; i++) rowBytes += items[i].Size;

            if (rowSum > 0)
            {
                if (rect.Width >= rect.Height)
                {
                    // Column spanning the full height of the remaining area.
                    var thickness = Math.Min(rect.Width, rowSum / side);
                    if (thickness > 0.01)
                    {
                        var y = rect.Y;
                        for (var i = start; i < end; i++)
                        {
                            var a = items[i].Size * scale;
                            var h = Math.Min(rect.Height * (a / rowSum), Math.Max(0, rect.Bottom - y));
                            DrawTile(ctx, items[i], new Rect(rect.X, y, thickness, h));
                            y += h;
                        }
                        rect = new Rect(rect.X + thickness, rect.Y, Math.Max(0, rect.Width - thickness), rect.Height);
                    }
                }
                else
                {
                    // Row spanning the full width of the remaining area.
                    var thickness = Math.Min(rect.Height, rowSum / side);
                    if (thickness > 0.01)
                    {
                        var x = rect.X;
                        for (var i = start; i < end; i++)
                        {
                            var a = items[i].Size * scale;
                            var w = Math.Min(rect.Width * (a / rowSum), Math.Max(0, rect.Right - x));
                            DrawTile(ctx, items[i], new Rect(x, rect.Y, w, thickness));
                            x += w;
                        }
                        rect = new Rect(rect.X, rect.Y + thickness, rect.Width, Math.Max(0, rect.Height - thickness));
                    }
                }
            }

            remaining -= rowBytes;
            if (remaining < 0) remaining = 0;
            start = end;
        }
    }

    private static double WorstRatio(double sum, double max, double min, double side)
    {
        if (sum <= 0 || min <= 0 || side <= 0) return double.MaxValue;
        var sideSq = side * side;
        var sumSq = sum * sum;
        return Math.Max(sideSq * max / sumSq, sumSq / (sideSq * min));
    }

    // ───────────────────────────── tiles ────────────────────────────────

    private void DrawTile(DrawingContext ctx, FileSystemNode node, Rect slot)
    {
        var w = slot.Width;
        var h = slot.Height;
        if (w < 0.75 || h < 0.75) return;

        _hitMap.Add(new TileHit(node, slot));

        // Inset for the gap between tiles; tiny tiles get a thinner gap so they stay visible.
        var inset = w > 6 && h > 6 ? 1.0 : 0.3;
        var r = new Rect(
            slot.X + inset,
            slot.Y + inset,
            Math.Max(0.1, w - inset * 2),
            Math.Max(0.1, h - inset * 2));

        var minSide = Math.Min(r.Width, r.Height);
        var radius = minSide >= 22 ? 5f : minSide >= 11 ? 2.5f : 0f;

        var cat = CategoryFor(node);
        var brush = TileBrushes[cat, VariantFor(node)];
        var darkText = DarkText[cat];
        var hovered = ReferenceEquals(node, _hoverNode);
        if (hovered)
        {
            _hoverFound = true;
        }

        ctx.FillRectangle(brush, r, radius);
        if (r.Width >= 10 && r.Height >= 10) ctx.FillRectangle(SheenBrush, r, radius);
        if (hovered) ctx.FillRectangle(HoverOverlayBrush, r, radius);

        if (!string.IsNullOrEmpty(node.Name) && r.Width >= 28 && r.Height >= 19)
        {
            // Dark scrim under light labels on coloured tiles keeps them readable.
            if (!darkText && r.Height >= 20) ctx.FillRectangle(ScrimBrush, r, radius);
            DrawTileLabel(ctx, node, r, darkText);
        }

        // Small "›" affordance on tiles that can be drilled into.
        if (node.IsDirectory && node.Children.Count > 0 && r.Width >= 66 && r.Height >= 44)
        {
            var pen = darkText ? DarkChevronPen : LightChevronPen;
            var x = r.Right - 15;
            var y = r.Top + 13;
            ctx.DrawLine(pen, new Point(x - 2.5, y - 4), new Point(x + 1.5, y));
            ctx.DrawLine(pen, new Point(x + 1.5, y), new Point(x - 2.5, y + 4));
        }

        if (hovered)
        {
            ctx.DrawRectangle(HoverGlowPen, r, radius);
            ctx.DrawRectangle(HoverOutlinePen, r, radius);
        }
        else if (minSide >= 10)
        {
            ctx.DrawRectangle(darkText ? DarkEdgePen : LightEdgePen, r, radius);
        }
    }

    private static void DrawTileLabel(DrawingContext ctx, FileSystemNode node, Rect r, bool darkText)
    {
        var name = node.Name;
        if (string.IsNullOrEmpty(name)) return;

        var w = r.Width;
        var h = r.Height;
        double pad, nameSize, sizeSize;
        int nameLines;
        bool wantSize;

        if (w >= 108 && h >= 52)
        {
            pad = 6; nameSize = 13; sizeSize = 10.5; nameLines = 2; wantSize = true;
        }
        else if (w >= 68 && h >= 36)
        {
            pad = 4; nameSize = 11.5; sizeSize = 10; nameLines = 1; wantSize = w >= 88 && h >= 42;
        }
        else if (w >= 40 && h >= 24)
        {
            pad = 4; nameSize = 10.5; sizeSize = 9.5; nameLines = 1; wantSize = false;
        }
        else if (w >= 28 && h >= 19)
        {
            pad = 2.5; nameSize = 9; sizeSize = 9; nameLines = 1; wantSize = false;
        }
        else
        {
            return;
        }

        var maxW = w - pad * 2;
        var maxH = h - pad * 2;
        if (maxW < 8 || maxH < 8) return;

        var nameBrush = darkText ? DarkTextBrush : LightTextBrush;
        var subBrush = darkText ? DarkSubTextBrush : LightSubTextBrush;

        FormattedText? sizeFt = wantSize ? MakeText(SizeText(node.Size), sizeSize, RegularFace, subBrush) : null;
        FormattedText? nameFt = null;

        if (sizeFt is not null)
        {
            var nameMaxH = maxH - sizeFt.Height - 2;
            if (nameMaxH >= nameSize * 1.55)
            {
                nameFt = MakeText(name, nameSize, SemiBoldFace, nameBrush, maxW, nameLines);
                nameFt.MaxTextHeight = nameMaxH;
            }
            else
            {
                sizeFt = null; // not enough height for two lines → name only
            }
        }

        if (nameFt is null)
        {
            nameFt = MakeText(name, nameSize, SemiBoldFace, nameBrush, maxW, nameLines);
            nameFt.MaxTextHeight = maxH;
        }

        var x = r.X + pad;
        var nameH = Math.Min(nameFt.Height, maxH);

        if (sizeFt is null)
        {
            var y = r.Y + Math.Max(pad, (h - nameH) / 2.0);
            ctx.DrawText(nameFt, new Point(x, y));
        }
        else
        {
            var y = r.Y + pad;
            ctx.DrawText(nameFt, new Point(x, y));
            var sy = y + nameH + 1;
            if (sy + sizeFt.Height <= r.Bottom - pad + 0.5)
                ctx.DrawText(sizeFt, new Point(x, sy));
        }
    }

    // ───────────────────────────── hover info bar ───────────────────────

    private void DrawHoverBar(DrawingContext ctx, Rect bounds, double bodyTop)
    {
        var node = _hoverNode;
        if (node is null || !_hoverFound) return;
        if (bounds.Width < 220 || bounds.Height - bodyTop < 72) return;

        const double barH = 30;
        var bar = new Rect(12, bounds.Height - 10 - barH, bounds.Width - 24, barH);
        var cy = bar.Y + barH / 2.0;

        ctx.FillRectangle(HoverBarBgBrush, bar, 8f);
        ctx.DrawRectangle(HoverBarBorderPen, bar, 8f);

        var cat = CategoryFor(node);
        ctx.DrawEllipse(TileBrushes[cat, VariantFor(node)], null, new Point(bar.X + 15, cy), 3.5, 3.5);

        var textLeft = bar.X + 26;
        var textRight = bar.Right - 12;
        var avail = textRight - textLeft;
        if (avail < 60) return;

        var name = string.IsNullOrEmpty(node.Name) ? "—" : node.Name;
        var nameMax = Math.Min(avail * 0.4, 220);
        var nameFt = MakeText(name, 12, SemiBoldFace, HoverNameBrush);
        if (nameFt.Width > nameMax)
        {
            nameFt.MaxTextWidth = Math.Max(20, nameMax);
            nameFt.Trimming = TextTrimming.CharacterEllipsis;
            nameFt.MaxLineCount = 1;
        }

        var x = textLeft;
        ctx.DrawText(nameFt, new Point(x, cy - nameFt.Height / 2.0));
        x += nameFt.Width;

        var meta = $"  ·  {SizeText(node.Size)}  ·  {node.PercentOfRoot:0.0}%  ·  ";
        var metaFt = MakeText(meta, 11.5, RegularFace, HoverMetaBrush);
        if (metaFt.Width > textRight - x) return; // not enough room — name only
        ctx.DrawText(metaFt, new Point(x, cy - metaFt.Height / 2.0));
        x += metaFt.Width;

        var pathAvail = textRight - x;
        if (pathAvail >= 40)
        {
            var pathFt = MakeText(node.FullPath, 11.5, RegularFace, HoverPathBrush, pathAvail, 1);
            ctx.DrawText(pathFt, new Point(x, cy - pathFt.Height / 2.0));
        }
    }

    // ───────────────────────────── empty states ─────────────────────────

    private static void DrawEmptyState(DrawingContext ctx, Rect area)
    {
        var cx = area.X + area.Width / 2.0;
        var cy = area.Y + area.Height / 2.0;

        if (area.Width < 160 || area.Height < 110)
        {
            var compact = MakeText(Loc.T("等待分析数据"), 11.5, RegularFace, EmptyHintBrush, Math.Max(20, area.Width - 16), 1);
            ctx.DrawText(compact, new Point(cx - compact.Width / 2.0, cy - compact.Height / 2.0));
            return;
        }

        var maxTextW = Math.Min(area.Width - 48, 440);
        var (titleFt, titleW) = CreateCenteredText(Loc.T("分析完成后，空间方块图会显示在这里"), 14.5, SemiBoldFace, EmptyTitleBrush, maxTextW);
        var (hintFt, hintW) = CreateCenteredText(Loc.T("也可以在「空间分析」中随时切换到列表视图"), 12, RegularFace, EmptyHintBrush, maxTextW);
        var textH = titleFt.Height + 10 + hintFt.Height;

        // Fit radar + text vertically (radar diameter 112 at full scale).
        var scale = Math.Min(1.0, Math.Min((area.Width - 80) / 150.0, (area.Height - 44 - textH) / 130.0));
        if (scale < 0.42)
        {
            var y0 = cy - textH / 2.0;
            ctx.DrawText(titleFt, new Point(cx - titleW / 2.0, y0));
            ctx.DrawText(hintFt, new Point(cx - hintW / 2.0, y0 + titleFt.Height + 10));
            return;
        }

        var radius = 56.0 * scale;
        var gap = 20.0 * scale;
        var blockH = radius * 2 + gap + textH;
        var top = area.Y + Math.Max(8, (area.Height - blockH) / 2.0);
        DrawRadar(ctx, cx, top + radius, radius);

        var ty = top + radius * 2 + gap;
        ctx.DrawText(titleFt, new Point(cx - titleW / 2.0, ty));
        ctx.DrawText(hintFt, new Point(cx - hintW / 2.0, ty + titleFt.Height + 10));
    }

    private static void DrawRadar(DrawingContext ctx, double cx, double cy, double r)
    {
        var center = new Point(cx, cy);
        ctx.DrawEllipse(null, RadarOuterPen, center, r, r);
        ctx.DrawEllipse(null, RadarMidPen, center, r * 0.66, r * 0.66);
        ctx.DrawEllipse(null, RadarInnerPen, center, r * 0.34, r * 0.34);
        ctx.DrawLine(RadarGridPen, new Point(cx - r - 8, cy), new Point(cx + r + 8, cy));
        ctx.DrawLine(RadarGridPen, new Point(cx, cy - r - 8), new Point(cx, cy + r + 8));

        const double sweepAngle = -0.66; // ≈ -38°, upper right
        var tip = new Point(cx + Math.Cos(sweepAngle) * r, cy + Math.Sin(sweepAngle) * r);
        ctx.DrawLine(RadarSweepPen, center, tip);
        var tailAngle = sweepAngle + 0.20;
        ctx.DrawLine(RadarSweepTailPen, center,
            new Point(cx + Math.Cos(tailAngle) * r * 0.82, cy + Math.Sin(tailAngle) * r * 0.82));

        const double blipAngle = 2.35;
        ctx.DrawEllipse(RadarBlipBrush, null, tip, 3, 3);
        ctx.DrawEllipse(RadarBlipBrush, null, center, 2.4, 2.4);
        ctx.DrawEllipse(RadarBlipVioletBrush, null,
            new Point(cx + Math.Cos(blipAngle) * r * 0.66, cy + Math.Sin(blipAngle) * r * 0.66), 2.4, 2.4);
    }

    private static void DrawNoChildren(DrawingContext ctx, Rect area, FileSystemNode node)
    {
        var cx = area.X + area.Width / 2.0;
        var cy = area.Y + area.Height / 2.0;

        if (area.Width < 140 || area.Height < 90)
        {
            var t = MakeText(SizeText(node.Size), 11.5, RegularFace, EmptyHintBrush, Math.Max(20, area.Width - 16), 1);
            ctx.DrawText(t, new Point(cx - t.Width / 2.0, cy - t.Height / 2.0));
            return;
        }

        var maxTextW = Math.Min(area.Width - 48, 420);
        var name = string.IsNullOrWhiteSpace(node.Name) ? Loc.T("（根目录）") : node.Name;
        var (titleFt, titleW) = CreateCenteredText(name, 14, SemiBoldFace, EmptyTitleBrush, maxTextW);
        var (descFt, descW) = CreateCenteredText(Loc.F("{0} · 没有可展开的子项", SizeText(node.Size)), 12, RegularFace, EmptyHintBrush, maxTextW);

        const double plate = 46;
        const double gap = 14;
        var textH = titleFt.Height + 8 + descFt.Height;
        var blockH = plate + gap + textH;
        var top = area.Y + Math.Max(8, (area.Height - blockH) / 2.0);

        // Minimal treemap glyph plate.
        var plateRect = new Rect(cx - plate / 2, top, plate, plate);
        ctx.FillRectangle(NoChildPlateBrush, plateRect, 12f);
        ctx.DrawRectangle(NoChildPlatePen, plateRect, 12f);
        var gx = plateRect.X + 10;
        var gy = plateRect.Y + 10;
        var gs = plate - 20;
        ctx.FillRectangle(NoChildGlyphBlueBrush, new Rect(gx, gy, gs * 0.46, gs), 2.5f);
        ctx.FillRectangle(NoChildGlyphVioletBrush, new Rect(gx + gs * 0.52, gy, gs * 0.48, gs * 0.44), 2.5f);
        ctx.FillRectangle(NoChildGlyphCyanBrush, new Rect(gx + gs * 0.52, gy + gs * 0.52, gs * 0.48, gs * 0.48), 2.5f);

        var ty = top + plate + gap;
        ctx.DrawText(titleFt, new Point(cx - titleW / 2.0, ty));
        ctx.DrawText(descFt, new Point(cx - descW / 2.0, ty + titleFt.Height + 8));
    }

    // ───────────────────────────── text helpers ─────────────────────────

    private static FormattedText MakeText(string text, double size, Typeface face, IBrush brush, double maxWidth = 0, int maxLines = 0)
    {
        var ft = new FormattedText(text, Culture, FlowDirection.LeftToRight, face, size, brush);
        if (maxWidth > 0)
        {
            ft.MaxTextWidth = maxWidth;
            ft.Trimming = TextTrimming.CharacterEllipsis;
        }
        if (maxLines > 0) ft.MaxLineCount = maxLines;
        return ft;
    }

    private static (FormattedText Text, double BoxWidth) CreateCenteredText(string text, double size, Typeface face, IBrush brush, double maxWidth)
    {
        var natural = MakeText(text, size, face, brush);
        if (natural.Width <= maxWidth) return (natural, natural.Width);
        natural.MaxTextWidth = maxWidth;
        natural.Trimming = TextTrimming.CharacterEllipsis;
        natural.TextAlignment = TextAlignment.Center;
        return (natural, maxWidth);
    }

    private static string SizeText(long bytes)
    {
        if (bytes <= 0) return "0 B";
        double s = bytes;
        var i = 0;
        while (s >= 1024 && i < SizeUnits.Length - 1) { s /= 1024; i++; }
        return i == 0 ? $"{(long)s} {SizeUnits[i]}" : $"{s:0.#} {SizeUnits[i]}";
    }

    // ───────────────────────────── colour helpers ───────────────────────

    private int CategoryFor(FileSystemNode node)
    {
        if (_categoryCache.TryGetValue(node, out var cat)) return cat;
        cat = Classify(node);
        if (_categoryCache.Count > 8192) _categoryCache.Clear();
        _categoryCache[node] = cat;
        return cat;
    }

    private static int Classify(FileSystemNode node)
    {
        if (node.IsDirectory) return CatDir;
        return node.Extension switch
        {
            // 图像
            ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".svg" or ".ico" or ".heic" or ".heif"
                or ".tif" or ".tiff" or ".raw" or ".psd" or ".avif" or ".jfif" => CatImage,
            // 视频
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".webm" or ".flv" or ".m4v" or ".mpg" or ".mpeg"
                or ".rmvb" or ".3gp" or ".vob" or ".m2ts" => CatVideo,
            // 音频
            ".mp3" or ".flac" or ".wav" or ".aac" or ".ogg" or ".m4a" or ".wma" or ".opus" or ".ape" or ".mid"
                or ".midi" or ".aiff" => CatAudio,
            // 压缩包 / 镜像
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".bz2" or ".xz" or ".iso" or ".cab" or ".tgz"
                or ".zst" or ".lz4" or ".jar" or ".apk" or ".zipx" => CatArchive,
            // 代码 / 配置
            ".cs" or ".js" or ".ts" or ".jsx" or ".tsx" or ".py" or ".java" or ".c" or ".cc" or ".cpp" or ".h"
                or ".hpp" or ".rs" or ".go" or ".json" or ".xml" or ".yml" or ".yaml" or ".html" or ".htm"
                or ".css" or ".scss" or ".less" or ".vue" or ".svelte" or ".sql" or ".sh" or ".ps1" or ".bat"
                or ".cmd" or ".php" or ".rb" or ".swift" or ".kt" or ".kts" or ".lua" or ".toml" or ".ini"
                or ".cfg" or ".conf" or ".gradle" or ".cmake" or ".dart" or ".scala" or ".sln" or ".csproj"
                or ".props" or ".targets" or ".axaml" or ".xaml" or ".razor" => CatCode,
            // 文档
            ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt" or ".md"
                or ".rtf" or ".csv" or ".odt" or ".ods" or ".odp" or ".epub" or ".log" => CatDoc,
            // 可执行 / 安装包 / 未知类型：中性石板灰（图例中归入「其他」）
            _ => CatOther,
        };
    }

    private static int VariantFor(FileSystemNode node)
    {
        var name = node.Name;
        if (string.IsNullOrEmpty(name)) return 2;
        return (name.GetHashCode() & 0x7FFFFFFF) % VariantCount;
    }

    private static void BuildPalette()
    {
        for (var c = 0; c < CategoryCount; c++)
        {
            var p = Palette[c];
            for (var v = 0; v < VariantCount; v++)
            {
                var t = (v - 2) / 2.0; // -1, -0.5, 0, +0.5, +1 (index 2 = base colour)
                var h = p.H + t * p.HueSpread;
                var s = Math.Clamp(p.S * (1 + t * 0.06), 0.0, 1.0);
                var l = Math.Clamp(p.L + t * p.LightSpread, 0.0, 1.0);
                TileBrushes[c, v] = new SolidColorBrush(FromHsl(h, s, l));
            }
        }
    }

    private static Color FromHsl(double h, double s, double l)
    {
        h %= 360.0;
        if (h < 0) h += 360.0;
        h /= 360.0;
        s = Math.Clamp(s, 0.0, 1.0);
        l = Math.Clamp(l, 0.0, 1.0);
        double r, g, b;
        if (s <= 0)
        {
            r = g = b = l;
        }
        else
        {
            var q = l < 0.5 ? l * (1 + s) : l + s - l * s;
            var p = 2 * l - q;
            r = Hue(p, q, h + 1.0 / 3);
            g = Hue(p, q, h);
            b = Hue(p, q, h - 1.0 / 3);
        }
        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round(r * 255), 0, 255),
            (byte)Math.Clamp(Math.Round(g * 255), 0, 255),
            (byte)Math.Clamp(Math.Round(b * 255), 0, 255));
    }

    private static double Hue(double p, double q, double t)
    {
        if (t < 0) t += 1;
        if (t > 1) t -= 1;
        if (t < 1.0 / 6) return p + (q - p) * 6 * t;
        if (t < 1.0 / 2) return q;
        if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
        return p;
    }

    private static IBrush Solid(byte r, byte g, byte b) => new SolidColorBrush(Color.FromRgb(r, g, b));
    private static IBrush Argb(byte a, byte r, byte g, byte b) => new SolidColorBrush(Color.FromArgb(a, r, g, b));

    private static LinearGradientBrush MakeVerticalGradient(params (Color Color, double Offset)[] stops)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = new GradientStops(),
        };
        foreach (var (color, offset) in stops)
            brush.GradientStops.Add(new GradientStop(color, offset));
        return brush;
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace DesktopOrganizer.Ui;

// The item index, not its row, identifies a live tile. A column change moves the
// same controls to new cells. Scrolling recycles only the rows leaving the viewport.
public sealed class LauncherGrid : Panel, IScrollInfo
{
    private readonly Dictionary<int, LauncherTile> _live = new();
    private readonly Stack<LauncherTile> _spare = [];
    private readonly List<int> _retired = [];
    private MainWindow? _host;
    private int _columns = 1;
    private double _cellWidth = 144;
    private double _rowHeight = 144;
    private double _offset;
    private int _pendingIndex = -1;
    private bool _continuation;
    private bool _warming;
    private int _capacity;

    internal IReadOnlyList<LauncherItem> Items { get; private set; } = Array.Empty<LauncherItem>();
    internal int RealizedCount => _live.Count;
    internal bool IsRealized(int index) => _live.ContainsKey(index);

    internal void SetItems(MainWindow host, LauncherItem[] items, int columns, double width, bool reset)
    {
        _host = host;
        var height = (TryFindResource("TileHeight") is double pixels ? pixels : 132) + 12;
        if (reset)
        {
            _offset = 0;
            _pendingIndex = -1;
        }
        else if (columns != _columns || _rowHeight != height)
        {
            var top = (int)(_offset / _rowHeight) * _columns;
            _offset = (top / columns + _offset % _rowHeight / _rowHeight) * height;
        }
        if (!ReferenceEquals(Items, items))
        {
            foreach (var spare in _spare) spare.DataContext = null;
        }
        Items = items;
        _capacity = Math.Min(_capacity, items.Length);
        _columns = columns;
        _cellWidth = width;
        _rowHeight = height;
        InvalidateMeasure();
    }

    // Reuse idle time to prepare a bounded number of controls for a larger viewport.
    // The dormant tiles have no item or icon request and never take keyboard focus.
    internal void PrepareCapacity(int columns, double height)
    {
        _capacity = Math.Min(Items.Count, Math.Min(96, columns * (int)Math.Ceiling(height / _rowHeight)));
        QueueWarmup();
    }

    private void QueueWarmup()
    {
        if (_warming || !IsVisible || Children.Count >= _capacity) return;
        _warming = true;
        _ = Dispatcher.InvokeAsync(() =>
        {
            _warming = false;
            if (!IsVisible || _continuation) return;
            var start = Stopwatch.GetTimestamp();
            while (Children.Count < _capacity && Stopwatch.GetElapsedTime(start).TotalMilliseconds < 3)
            {
                var tile = new LauncherTile { Host = _host, DataContext = null, Visibility = Visibility.Hidden };
                Children.Add(tile);
                tile.Measure(new Size(_cellWidth - 12, _rowHeight - 12));
                tile.Visibility = Visibility.Collapsed;
                _spare.Push(tile);
            }
            QueueWarmup();
        }, DispatcherPriority.ContextIdle);
    }

    private void ResumeLayout()
    {
        _continuation = false;
        if (IsVisible) InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size available)
    {
        var extent = ((Items.Count + _columns - 1) / _columns) * _rowHeight;
        var height = double.IsInfinity(available.Height) ? extent : available.Height;
        var width = double.IsInfinity(available.Width) ? _cellWidth * _columns : available.Width;
        if (_pendingIndex >= 0)
        {
            var y = _pendingIndex / _columns * _rowHeight;
            _offset = Math.Clamp(_offset, y - Math.Max(0, height - _rowHeight), y);
            _pendingIndex = -1;
        }
        _offset = Math.Clamp(_offset, 0, Math.Max(0, extent - height));
        if (ExtentHeight != extent || ViewportHeight != height || ViewportWidth != width || VerticalOffset != _offset)
        {
            ExtentHeight = extent;
            ViewportHeight = height;
            ViewportWidth = width;
            VerticalOffset = _offset;
            ScrollOwner?.InvalidateScrollInfo();
        }

        var first = (int)(_offset / _rowHeight) * _columns;
        var end = Math.Min(Items.Count, (int)Math.Ceiling((_offset + height) / _rowHeight) * _columns);
        _retired.Clear();
        foreach (var index in _live.Keys)
            if (index < first || index >= end) _retired.Add(index);
        _retired.Sort();
        for (var i = _retired.Count - 1; i >= 0; i--)
        {
            var index = _retired[i];
            var tile = _live[index];
            _live.Remove(index);
            tile.Visibility = Visibility.Collapsed;
            if (index >= Items.Count || !ReferenceEquals(tile.DataContext, Items[index])) tile.DataContext = null;
            _spare.Push(tile);
        }

        var cell = new Size(_cellWidth - 12, _rowHeight - 12);
        var start = Stopwatch.GetTimestamp();
        for (var i = first; i < end; i++)
        {
            if (!_live.TryGetValue(i, out var tile))
            {
                if (_spare.Count == 0 && IsVisible && i > first &&
                    (_continuation || Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 5))
                {
                    if (!_continuation)
                    {
                        _continuation = true;
                        _ = Dispatcher.InvokeAsync(ResumeLayout, DispatcherPriority.Background);
                    }
                    break;
                }
                if (!_spare.TryPop(out tile))
                {
                    tile = new LauncherTile { Host = _host };
                    Children.Add(tile);
                }
                else tile.Visibility = Visibility.Visible;
                _live.Add(i, tile);
            }
            if (!Equals(tile.DataContext, Items[i])) tile.DataContext = Items[i];
            tile.Measure(cell);
        }
        if (!_continuation) QueueWarmup();
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var left = (finalSize.Width - _columns * _cellWidth) / 2 + 6;
        foreach (var (index, tile) in _live)
            tile.Arrange(new Rect(left + index % _columns * _cellWidth, index / _columns * _rowHeight - _offset,
                _cellWidth - 12, _rowHeight - 12));
        return finalSize;
    }

    internal void Reveal(int index)
    {
        if (index < 0 || index >= Items.Count) return;
        _pendingIndex = index;
        InvalidateMeasure();
    }

    public ScrollViewer? ScrollOwner { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentHeight { get; private set; }
    public double ViewportHeight { get; private set; }
    public double ViewportWidth { get; private set; }
    public double VerticalOffset { get; private set; }
    public double ExtentWidth => ViewportWidth;
    public double HorizontalOffset => 0;

    public void SetVerticalOffset(double value)
    {
        var next = Math.Clamp(value, 0, Math.Max(0, ExtentHeight - ViewportHeight));
        if (double.IsNaN(next) || _offset == next) return;
        _pendingIndex = -1;
        _offset = next;
        InvalidateMeasure();
    }
    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (visual is null || visual == this || !IsAncestorOf(visual)) return Rect.Empty;
        var result = visual.TransformToAncestor(this).TransformBounds(rectangle);
        if (result.Top < 0) SetVerticalOffset(_offset + result.Top);
        else if (result.Bottom > ViewportHeight) SetVerticalOffset(_offset + result.Bottom - ViewportHeight);
        return result;
    }
    public void LineUp() => SetVerticalOffset(_offset - 32);
    public void LineDown() => SetVerticalOffset(_offset + 32);
    public void MouseWheelUp() => SetVerticalOffset(_offset - WheelStep);
    public void MouseWheelDown() => SetVerticalOffset(_offset + WheelStep);
    private double WheelStep => SystemParameters.WheelScrollLines < 0 ? ViewportHeight : SystemParameters.WheelScrollLines * 32;
    public void PageUp() => SetVerticalOffset(_offset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(_offset + ViewportHeight);
    public void SetHorizontalOffset(double offset) { }
    public void LineLeft() { }
    public void LineRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void PageLeft() { }
    public void PageRight() { }
}

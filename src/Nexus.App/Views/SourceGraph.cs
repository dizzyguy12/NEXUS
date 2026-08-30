namespace Nexus.App.Views;

using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Nexus.App.ViewModels;
using Nexus.Core.Providers;

/// <summary>
/// The connected-sources diagram: a central NEXUS node with one satellite per provider.
///
/// This is the one place the HUD influence is strongest, and every mark it draws is real:
/// node colour is the provider's actual health, and a node only pulses while that source
/// is genuinely being queried. Nothing animates to look busy.
/// </summary>
public sealed class SourceGraph : FrameworkElement
{
    /// <summary>The nodes to draw.</summary>
    public static readonly DependencyProperty NodesProperty = DependencyProperty.Register(
        nameof(Nodes),
        typeof(System.Collections.IEnumerable),
        typeof(SourceGraph),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnNodesChanged));

    private readonly List<SourceNodeViewModel> _tracked = [];
    private double _pulsePhase;
    private bool _pulseRunning;

    /// <summary>Creates the control.</summary>
    public SourceGraph()
    {
        ClipToBounds = true;
        IsHitTestVisible = false;
    }

    /// <summary>The bound node collection.</summary>
    public System.Collections.IEnumerable? Nodes
    {
        get => (System.Collections.IEnumerable?)GetValue(NodesProperty);
        set => SetValue(NodesProperty, value);
    }

    private static void OnNodesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SourceGraph graph)
        {
            graph.Rebind(e.OldValue as System.Collections.IEnumerable, e.NewValue as System.Collections.IEnumerable);
        }
    }

    private void Rebind(System.Collections.IEnumerable? oldValue, System.Collections.IEnumerable? newValue)
    {
        if (oldValue is INotifyCollectionChanged oldCollection)
        {
            oldCollection.CollectionChanged -= OnCollectionChanged;
        }

        foreach (var node in _tracked)
        {
            node.PropertyChanged -= OnNodePropertyChanged;
        }

        _tracked.Clear();

        if (newValue is INotifyCollectionChanged newCollection)
        {
            newCollection.CollectionChanged += OnCollectionChanged;
        }

        if (newValue is not null)
        {
            foreach (var item in newValue)
            {
                if (item is SourceNodeViewModel node)
                {
                    node.PropertyChanged += OnNodePropertyChanged;
                    _tracked.Add(node);
                }
            }
        }

        UpdatePulse();
        InvalidateVisual();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        Rebind(null, Nodes);

    private void OnNodePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SourceNodeViewModel.IsActive))
        {
            UpdatePulse();
        }

        InvalidateVisual();
    }

    /// <summary>
    /// The pulse loop runs only while at least one source is being searched. When nothing
    /// is happening the control is completely static and costs nothing to keep on screen.
    /// </summary>
    private void UpdatePulse()
    {
        var shouldRun = _tracked.Any(n => n.IsActive);

        if (shouldRun == _pulseRunning)
        {
            return;
        }

        _pulseRunning = shouldRun;

        if (shouldRun)
        {
            CompositionTarget.Rendering += OnRendering;
        }
        else
        {
            CompositionTarget.Rendering -= OnRendering;
            _pulsePhase = 0;
            InvalidateVisual();
        }
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        _pulsePhase = (_pulsePhase + 0.022) % 1.0;
        InvalidateVisual();
    }

    /// <inheritdoc />
    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);

        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 20 || height <= 20 || _tracked.Count == 0)
        {
            return;
        }

        var centre = new Point(width / 2, height / 2);
        var radius = Math.Min(width, height) / 2 - 18;
        if (radius <= 8)
        {
            return;
        }

        var linkPen = new Pen(Resolve("Nexus.Accent.Deep", Colors.Teal), 1.0) { DashStyle = new DashStyle([3, 4], 0) };
        linkPen.Freeze();

        var ringPen = new Pen(Resolve("Nexus.Border.Subtle", Colors.DimGray), 1.0);
        ringPen.Freeze();

        // Orbit guide.
        context.DrawEllipse(null, ringPen, centre, radius, radius);

        var centreBrush = Resolve("Nexus.Accent.Primary", Colors.Cyan);
        var mutedBrush = Resolve("Nexus.Text.Muted", Colors.Gray);

        foreach (var node in _tracked)
        {
            var angle = node.AngleDegrees * Math.PI / 180.0;
            var point = new Point(centre.X + (Math.Cos(angle) * radius), centre.Y + (Math.Sin(angle) * radius));

            context.DrawLine(linkPen, centre, point);

            var colour = HealthBrush(node.Health);

            // An active source gets an expanding halo, sized by the shared pulse phase.
            if (node.IsActive)
            {
                var haloRadius = 5 + (_pulsePhase * 9);
                var halo = new SolidColorBrush(colour.Color) { Opacity = 0.35 * (1 - _pulsePhase) };
                halo.Freeze();
                context.DrawEllipse(halo, null, point, haloRadius, haloRadius);
            }

            context.DrawEllipse(colour, null, point, 4.0, 4.0);

            // Labels sit outside the orbit, nudged so they never overlap the node.
            var text = new FormattedText(
                node.Label,
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface(TryFindFont(), FontStyles.Normal, FontWeights.Medium, FontStretches.Normal),
                8.5,
                mutedBrush,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);

            var labelOffset = new Vector(Math.Cos(angle), Math.Sin(angle)) * 11;
            var labelPoint = new Point(
                point.X + labelOffset.X - (text.Width / 2),
                point.Y + labelOffset.Y - (text.Height / 2));

            // Keep labels inside the control rather than clipping them at the edge.
            labelPoint.X = Math.Clamp(labelPoint.X, 0, Math.Max(0, width - text.Width));
            labelPoint.Y = Math.Clamp(labelPoint.Y, 0, Math.Max(0, height - text.Height));

            context.DrawText(text, labelPoint);
        }

        // The nexus itself.
        var corePen = new Pen(centreBrush, 1.2);
        corePen.Freeze();
        context.DrawEllipse(null, corePen, centre, 8, 8);
        context.DrawEllipse(centreBrush, null, centre, 3.2, 3.2);
    }

    private SolidColorBrush HealthBrush(ProviderHealth health) => health switch
    {
        ProviderHealth.Ready => Resolve("Nexus.Status.Success", Colors.LimeGreen),
        ProviderHealth.RateLimited => Resolve("Nexus.Status.Warning", Colors.Orange),
        ProviderHealth.Unauthorized or ProviderHealth.Error => Resolve("Nexus.Status.Danger", Colors.OrangeRed),
        _ => Resolve("Nexus.Status.Idle", Colors.Gray),
    };

    private SolidColorBrush Resolve(string key, Color fallback)
    {
        if (TryFindResource(key) is SolidColorBrush brush)
        {
            return brush;
        }

        var created = new SolidColorBrush(fallback);
        created.Freeze();
        return created;
    }

    private static FontFamily TryFindFont() =>
        Application.Current?.TryFindResource("Nexus.Font.Mono") as FontFamily ?? new FontFamily("Consolas");
}

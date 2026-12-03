using QPlayer.ViewModels;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;

namespace QPlayer.Views;

public class WaveFormCanvas : FrameworkElement
{
    private static readonly Brush peakBrush = new SolidColorBrush(Color.FromArgb(200, 10, 90, 255));
    private static readonly Brush rmsBrush = new SolidColorBrush(Color.FromArgb(200, 10, 30, 220));
    private readonly StreamGeometry geometryPeak;
    private readonly StreamGeometry geometryRMS;
    private readonly RectangleGeometry clipGeometry;

    public WaveFormRenderer? Renderer
    {
        get { return (WaveFormRenderer)GetValue(RendererProperty); }
        set { SetValue(RendererProperty, value); }
    }

    // Using a DependencyProperty as the backing store for Renderer.  This enables animation, styling, binding, etc...
    public static readonly DependencyProperty RendererProperty =
        DependencyProperty.Register(nameof(Renderer), typeof(WaveFormRenderer), typeof(WaveFormCanvas), new PropertyMetadata(RendererChanged));

    public WaveFormCanvas()
    {
        geometryPeak = new();
        geometryRMS = new();

        clipGeometry = new(new Rect(0, 0, 1, 1));
    }

    private static void RendererChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var oldRenderer = e.OldValue as WaveFormRenderer;
        var newRenderer = e.NewValue as WaveFormRenderer;
        if (d is not WaveFormCanvas wfc)
            return;

        oldRenderer?.OnInvalidate -= wfc.InvalidateVisual;
        newRenderer?.OnInvalidate += wfc.InvalidateVisual;
    }

    protected override GeometryHitTestResult? HitTestCore(GeometryHitTestParameters hitTestParameters)
    {
        if (hitTestParameters.HitGeometry.Bounds.IntersectsWith(clipGeometry.Bounds))
            return new GeometryHitTestResult(this, IntersectionDetail.NotCalculated);
        return null;
    }

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters)
    {
        if (clipGeometry.Bounds.Contains(hitTestParameters.HitPoint))
            return new PointHitTestResult(this, hitTestParameters.HitPoint);
        return null;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new NullAutomationPeer(this, "Waveform");

    protected override void OnRender(DrawingContext ctx)
    {
        if (Renderer is not WaveFormRenderer renderer)
            return;

        /*if (renderer.UseGPU && renderer.RenderGPU(out var tex))
        {
            var w = renderer.Width;
            var h = renderer.Height;
            if (w != clipGeometry.Rect.Width || h != clipGeometry.Rect.Height)
                clipGeometry.Rect = new Rect(0, 0, w, h);

            ctx.DrawImage(tex, clipGeometry.Rect);
            return;
        }*/

        if (renderer.Render())
        {
            var w = renderer.Width;
            var h = renderer.Height;
            if (w != clipGeometry.Rect.Width || h != clipGeometry.Rect.Height)
                clipGeometry.Rect = new Rect(0, 0, w, h);

            geometryPeak.Clear();
            using (var context = geometryPeak.Open())
            {
                context.BeginFigure(new(0, h * .5), true, true);
                context.PolyLineTo(renderer.PeakPoints, false, false);
                context.Close();
            }
            geometryRMS.Clear();
            using (var context = geometryRMS.Open())
            {
                context.BeginFigure(new(0, h * .5), true, true);
                context.PolyLineTo(renderer.RMSPoints, false, false);
                context.Close();
            }
        }
        else
        {
            if (renderer.PeakPoints.Count == 0)
            {
                geometryPeak.Clear();
                geometryRMS.Clear();
            }
        }

        ctx.PushClip(clipGeometry);
        //ctx.PushTransform();
        ctx.DrawGeometry(null, null, clipGeometry);
        ctx.DrawGeometry(peakBrush, null, geometryPeak);
        ctx.DrawGeometry(rmsBrush, null, geometryRMS);
        //ctx.Pop();
        ctx.Pop();
    }
}

using System.Windows;

namespace Invoice.App;

internal sealed class PreviewGeometry
{
    private Size viewport;
    private Size page;
    public Rect Bounds { get; private set; } = Rect.Empty;
    public double Zoom { get; private set; } = 1;

    public void SetPage(Size size)
    {
        page = size;
        Fit();
    }

    public void Resize(Size size)
    {
        var center = RelativePoint(new Point(viewport.Width / 2, viewport.Height / 2));
        viewport = size;
        Place(center, new Point(viewport.Width / 2, viewport.Height / 2));
    }

    public void Fit()
    {
        Zoom = 1;
        Place(new Point(.5, .5), new Point(viewport.Width / 2, viewport.Height / 2));
    }

    public void Scroll(Point anchor, int delta)
    {
        if (Bounds.IsEmpty) return;
        var point = RelativePoint(anchor);
        double next = Zoom * Math.Pow(1.15, delta / 120d);
        double scale = next * Math.Min(viewport.Width / page.Width, viewport.Height / page.Height);
        if (scale <= 0 || !double.IsFinite(scale * Math.Max(page.Width, page.Height))) return;
        Zoom = next;
        Place(point, anchor);
    }

    public void Pan(Vector movement)
    {
        if (!Bounds.IsEmpty) Place(new Point(), Bounds.Location + movement);
    }

    private Point RelativePoint(Point point) => Bounds.IsEmpty ? new Point(.5, .5) :
        new Point((point.X - Bounds.X) / Bounds.Width, (point.Y - Bounds.Y) / Bounds.Height);

    private void Place(Point pagePoint, Point anchor)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0 || page.Width <= 0 || page.Height <= 0)
        {
            Bounds = Rect.Empty;
            return;
        }

        double scale = Zoom * Math.Min(viewport.Width / page.Width, viewport.Height / page.Height);
        double width = page.Width * scale, height = page.Height * scale;
        Bounds = new Rect(
            Limit(anchor.X - pagePoint.X * width, viewport.Width, width),
            Limit(anchor.Y - pagePoint.Y * height, viewport.Height, height), width, height);
    }

    private static double Limit(double position, double viewport, double image) =>
        image <= viewport ? (viewport - image) / 2 : Math.Clamp(position, viewport - image, 0);
}

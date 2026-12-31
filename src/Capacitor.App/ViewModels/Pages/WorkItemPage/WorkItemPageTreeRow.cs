using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media;

namespace Capacitor.App.ViewModels.Pages.WorkItemPage;

public sealed record WorkItemPageTreeRow(
    WorkItemPagePart Item,
    ReadOnlyCollection<bool> ConnectorContinues,
    bool HasChildren,
    bool IsSubsequentRoot,
    ReadOnlyCollection<string> AdditionalBlockerTitles
  ) {
    public const double Height = 34;
    const double IndentPerDepth = 20;
    const double IconCenterX = 17;
    const double IconRadius = 7;
    const double IconClearance = 3;
    const double CornerRadius = 4;
    const double RootSpacing = 10;
    const double MiddleY = Height / 2;

    public int Depth => ConnectorContinues.Count;

    public Thickness IndentMargin => new(Depth * IndentPerDepth, 0, 0, 0);
    public Thickness TopMargin => new(0, IsSubsequentRoot ? RootSpacing : 0, 0, 0);

    public string AdditionalBlockersLabel => AdditionalBlockerTitles.Count == 1 ? "+1 blocker" : $"+{AdditionalBlockerTitles.Count} blockers";
    public string AdditionalBlockersToolTip => $"Also blocked by {string.Join(", ", AdditionalBlockerTitles)}";

    public Geometry? ConnectorGeometry {
        get {
            if (Depth == 0 && !HasChildren) return null;
            var geometry = new StreamGeometry();
            using (var context = geometry.Open()) {
                DrawColumnConnectors(context);
                DrawParentConnector(context);
                DrawChildConnector(context);
            }
            return geometry;
        }
    }

    void DrawColumnConnectors(StreamGeometryContext context) {
        for (var column = 0; column < Depth; column++)
            if (ConnectorContinues[column]) DrawLine(context, new(CenterX(column), 0), new(CenterX(column), Height));
    }

    void DrawParentConnector(StreamGeometryContext context) {
        if (Depth == 0) return;
        var parentX = CenterX(Depth - 1);
        var iconEdgeX = CenterX(Depth) - IconRadius - IconClearance;

        if (ConnectorContinues[^1]) {
            DrawLine(context, new(parentX, MiddleY), new(iconEdgeX, MiddleY));
            return;
        }
        context.BeginFigure(new(parentX, 0), isFilled: false);
        context.LineTo(new(parentX, MiddleY - CornerRadius));
        context.QuadraticBezierTo(new(parentX, MiddleY), new(parentX + CornerRadius, MiddleY));
        context.LineTo(new(iconEdgeX, MiddleY));
        context.EndFigure(isClosed: false);
    }

    void DrawChildConnector(StreamGeometryContext context) {
        if (!HasChildren) return;
        var x = CenterX(Depth);
        DrawLine(context, new(x, MiddleY + IconRadius + IconClearance), new(x, Height));
    }

    static void DrawLine(StreamGeometryContext context, Point from, Point to) {
        context.BeginFigure(from, isFilled: false);
        context.LineTo(to);
        context.EndFigure(isClosed: false);
    }

    static double CenterX(int column) => column * IndentPerDepth + IconCenterX;
}

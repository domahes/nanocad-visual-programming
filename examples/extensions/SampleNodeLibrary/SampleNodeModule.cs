using System;
using System.Collections.ObjectModel;
using Graph.Core;

namespace SampleNodeLibrary;

/// <summary>Example trusted C# node library loaded dynamically without rebuilding Graph.Core.</summary>
public sealed class SampleNodeModule : IGraphNodeModule
{
    public string ModuleId => "sample.geometry";
    public Version Version => new(1, 0, 0);
    public int ContractVersion => 1;

    public void RegisterNodes(IGraphNodeRegistry registry)
    {
        var rectDescriptor = new NodeDescriptor(
            "Sample.Rectangle",
            "Прямоугольник (ext)",
            "Расширения",
            "Замкнутая полилиния прямоугольника по точке угла, ширине и высоте.",
            "Polyline",
            Array.AsReadOnly(new[]
            {
                new PortDescriptor("origin", "Point", "origin", "Левый нижний угол"),
                new PortDescriptor("width", "Number", "width", "Ширина (> 0)"),
                new PortDescriptor("height", "Number", "height", "Высота (> 0)")
            }),
            IsOutputCandidate: true,
            Constraints: Array.AsReadOnly(new[] { "width > 0", "height > 0" }));

        registry.Register(rectDescriptor, ctx =>
        {
            var origin = (Point2)ctx.Inputs["origin"];
            double w = (double)ctx.Inputs["width"];
            double h = (double)ctx.Inputs["height"];
            if (!double.IsFinite(w) || w <= 0)
                throw new GraphException($"Ширина прямоугольника «{ctx.Id}» должна быть больше 0.", "invalid_dimension", ctx.Id, "width");
            if (!double.IsFinite(h) || h <= 0)
                throw new GraphException($"Высота прямоугольника «{ctx.Id}» должна быть больше 0.", "invalid_dimension", ctx.Id, "height");

            var points = Array.AsReadOnly(new[]
            {
                origin,
                new Point2(origin.X + w, origin.Y),
                new Point2(origin.X + w, origin.Y + h),
                new Point2(origin.X, origin.Y + h)
            });
            return new Polyline2(ctx.Id, points, Closed: true);
        });

        var diagDescriptor = new NodeDescriptor(
            "Sample.DiagonalLength",
            "Диагональ (ext)",
            "Расширения",
            "Вычисляет длину диагонали прямоугольника по ширине и высоте.",
            "Number",
            Array.AsReadOnly(new[]
            {
                new PortDescriptor("width", "Number", "width", "Ширина"),
                new PortDescriptor("height", "Number", "height", "Высота")
            }),
            IsOutputCandidate: false);

        registry.Register(diagDescriptor, ctx =>
        {
            double w = (double)ctx.Inputs["width"];
            double h = (double)ctx.Inputs["height"];
            return Math.Sqrt(w * w + h * h);
        });
    }
}

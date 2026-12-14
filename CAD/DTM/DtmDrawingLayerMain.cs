using CAD.Canvas;
using System.Collections.Generic;
using System.Windows;
using CAD.Export;
using GeoBase.Utils;
using Color = System.Drawing.Color;
using CAD.Utils;
using System;
using System.Linq;
using CAD.DTM.Gui;
using CAD.DTM.Configuration;

namespace CAD.DTM
{
    public class DtmDrawingLayerMain : ICanvasLayer
    {
        readonly IDtmMain _dtmMain;
        readonly Dictionary<string, ICanvasLayer> _layers = new Dictionary<string, ICanvasLayer>();

        public DtmDrawingLayerMain(IDtmMain dtmMain)
        {
            Name = "Dtm";
            Visible = true;
            Enabled = true;
            _dtmMain = dtmMain;
            CreateDrawingObjects();
        }

        void CreateDrawingObjects()
        {
            foreach (var group in _dtmMain.GetElementGroups())
            {
                _layers[group.Key] = new DtmDrawingGroup(group.Key, group.Value);
            }
        }

        public string Id => "Dtm";

        /// <summary>Visibility of the element groups (layer manager), kept in a project file.</summary>
        internal IReadOnlyDictionary<string, bool> GroupVisibility => _layers.ToDictionary(l => l.Key, l => l.Value.Visible);

        internal void RestoreGroupVisibility(IReadOnlyDictionary<string, bool> visibility)
        {
            foreach (var (name, visible) in visibility)
                if (_layers.TryGetValue(name, out var layer)) layer.Visible = visible;
        }
        /// <summary>
        /// Areas are filled with an opaque color, so they are drawn first, then lines and points on top.
        /// Otherwise a point (e.g. a definition point of a building) hides under an area drawn after it.
        /// </summary>
        internal static int DrawOrder(ICanvasLayer layer) => (layer as IDtmDrawingGroup)?.Options?.ElementType switch
        {
            DtmElementType.Plocha => 0,
            DtmElementType.Linie => 1,
            DtmElementType.DefinicniBod => 2,
            DtmElementType.Bod => 3,
            _ => 1
        };

        internal IEnumerable<ICanvasLayer> LayersInDrawOrder => _layers.Values.OrderBy(DrawOrder);

        public void Draw(ICanvas canvas, Rect unitrect)
        {
            foreach (var layer in LayersInDrawOrder)
            {
                if (!layer.Visible) continue;
                layer.Draw(canvas, unitrect);
            }

            DtmPolygonGeometry bbox = null;
            if (_dtmMain.UdajeOVydeji != null)
            {
                bbox = _dtmMain.UdajeOVydeji.Polygon;
            }
            else if (_dtmMain.UdajeOZmenach != null)
            {
                bbox = _dtmMain.UdajeOZmenach.Polygon;
            }
            if (bbox != null)
            {
                var pen = canvas.CreatePen(Color.FromArgb(100, 209, 231, 235), 0.01f);
                pen.EndCap = System.Drawing.Drawing2D.LineCap.Round;
                pen.StartCap = System.Drawing.Drawing2D.LineCap.Round;
                ProcessLines(bbox, (p1, p2) =>
                {
                    canvas.DrawLine(canvas, pen, p1, p2);
                    return false;
                });
            }
        }

        bool ProcessLines(DtmPolygonGeometry geometry, Func<UnitPoint, UnitPoint, bool> doAction)
        {
            var points = geometry.Points;
            var p1 = new UnitPoint(points[0].X, points[0].Y);
            var p2 = new UnitPoint();
            for (var i = 1; i < points.Count; i++)
            {
                p2.X = points[i].X;
                p2.Y = points[i].Y;
                if (doAction(p1, p2))
                    return true;
                (p1, p2) = (p2, p1);
            }
            return false;
        }


        public ISnapPoint SnapPoint(ICanvas canvas, UnitPoint point, List<IDrawObject> otherobj)
        {
            foreach (var layer in _layers)
            {
                if (!layer.Value.Visible) continue;
                var snap = layer.Value.SnapPoint(canvas, point, otherobj);
                if (snap != null)
                    return snap;
            }
            return null;

        }

        public IEnumerable<IDrawObject> Objects => null;
        public IDrawObject FindObject(IDtmElement element)
        {
            if (!Visible || element == null || element.IsDeleted || element.EvaluateZapisObjektuForGui() == 'd') return null;
            return _layers.Values.Where(l => l.Visible).SelectMany(l => l.Objects)
                .FirstOrDefault(o => o is IDtmDrawingElement drawing && ReferenceEquals(drawing.GetDtmElement, element));
        }
        public bool Enabled { get; set; }
        public bool Visible { get; set; }
        public Color Color { get; set; }
        public double Width { get; set; }
        public string Name { get; set; }
        public string DtmLineElementSelected { get; set; }
        public string DtmPointSelected { get; set; }
        public string DtmAreaSelected { get; set; }

        public Rect GetBoundingRect(ICanvas canvas)
        {
            var bb = Rect.Empty;
            foreach (var layer in _layers)
            {
                if (!layer.Value.Visible) continue;
                bb = WPFToFormConverter.unionRect(bb, layer.Value.GetBoundingRect(canvas));
            }
            return bb;
        }

        public void GetHitObjects(List<IDrawObject> selected, ICanvas canvas, Rect selection, bool anyPoint)
        {
            foreach (var layer in _layers)
            {
                if (!layer.Value.Visible) continue;
                layer.Value.GetHitObjects(selected, canvas, selection, anyPoint);
            }

        }

        public void GetHitObjects(List<IDrawObject> aHitObjects, ICanvas canvas, UnitPoint point)
        {
            foreach (var layer in _layers)
            {
                if (!layer.Value.Visible) continue;
                layer.Value.GetHitObjects(aHitObjects, canvas, point);
            }
        }

        public void AddObject(IDrawObject drawobject)
        {
            var dtmElement = (IDtmDrawingElement)drawobject;
            dtmElement.GetDtmElement.IsDeleted = false;
            _dtmMain.AddElementIfNotExist(dtmElement.Group.Name, dtmElement.GetDtmElement);
            if (_layers.TryGetValue(dtmElement.Group.Name, out var layer))
            {
                layer.AddObject(drawobject);
            }
            else
            {
                _layers[dtmElement.Group.Name] = new DtmDrawingGroup(dtmElement.Group.Name, drawobject);
            }
        }

        public void Export(IExport export)
        {
            foreach (var layer in _layers)
            {
                layer.Value.Export(export);
            }
        }

        public void DeleteObjects(IEnumerable<IDrawObject> objects, List<Tuple<ICanvasLayer, IDrawObject>> deletedObjects)
        {
            var localDeletedObjects = new List<Tuple<ICanvasLayer, IDrawObject>>();
            foreach (var layer in _layers.Where(layer => layer.Value.Visible))
            {
                layer.Value.DeleteObjects(objects, localDeletedObjects);
            }

            foreach (var delObj in localDeletedObjects)
            {
                var dtmElement = (IDtmDrawingElement)delObj.Item2;
                dtmElement.GetDtmElement.IsDeleted = true;
                deletedObjects.Add(new Tuple<ICanvasLayer, IDrawObject>(this, delObj.Item2));
            }
        }

        public bool ShowLayerManager()
        {
            var dialog = new DtmLayerManager();
            foreach (var layer in _layers)
            {
                var dtmGroup = layer.Value as IDtmDrawingGroup;
                dialog.AddElement(dtmGroup.Options.ElementType.ToString(), layer.Key, layer.Value.Visible);
            }
            if (!dialog.ShowDialog().GetValueOrDefault(false))
                return false;
            foreach (var layer in _layers)
            {
                var dtmGroup = layer.Value as IDtmDrawingGroup;
                layer.Value.Visible = dialog.IsVisibleElement(dtmGroup.Options.ElementType.ToString(), layer.Key);
            }
            return true;
        }
    }
}

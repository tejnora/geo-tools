using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using CAD.DTM;
using CAD.DTM.Configuration;
using CAD.DTM.Elements;
using CAD.DTM.Validation;

namespace CAD.Persistence
{
    /// <summary>
    /// Complete state of <see cref="DtmMain"/> in a project file: every record (reference records included), its
    /// attribute values, geometry, kind of change, deletion flag and the original geometry used by the change validation.
    /// Unlike the JVF DTM export it needs no valid data and loses nothing.
    /// </summary>
    internal static class DtmProjectSerializer
    {
        const int Version = 1;

        public static XDocument Save(DtmMain main, IReadOnlyDictionary<string, bool> groupVisibility = null)
        {
            var root = new XElement("GeoCadDtm",
                new XAttribute("version", Version),
                new XAttribute("idAllocator", main.IdAllocator));
            if (main.UdajeOVydeji != null)
            {
                var vydej = main.UdajeOVydeji;
                root.Add(new XElement("UdajeOVydeji",
                    new XAttribute("datumPlatnosti", vydej.DatumPlatnosti.ToString("O", CultureInfo.InvariantCulture)),
                    new XAttribute("typDatoveSady", vydej.TypDatoveSady),
                    vydej.Polygon == null ? null : WriteGeometry(vydej.Polygon)));
            }
            if (main.UdajeOZmenach != null)
                root.Add(new XElement("UdajeOZmenach", main.UdajeOZmenach.Polygon == null ? null : WriteGeometry(main.UdajeOZmenach.Polygon)));
            if (main.IndeticalPointsMapping?.Count > 0)
                root.Add(new XElement("IdenticalPoints", main.IndeticalPointsMapping.Select(p => new XElement("Map", new XAttribute("key", p.Key), new XAttribute("value", p.Value ?? "")))));

            foreach (var (name, group) in main.GetElementGroups())
            {
                var groupElement = new XElement("Group", new XAttribute("name", name));
                if (group is DtmElementsGroup data)
                {
                    AddAttribute(groupElement, "objektovyTypNazev", data.ObjektovyTypNazev);
                    AddAttribute(groupElement, "codeBase", data.CodeBase);
                    AddAttribute(groupElement, "codeSuffix", data.CodeSuffix);
                    AddAttribute(groupElement, "kategorieObjektu", data.KategorieObjektu);
                    AddAttribute(groupElement, "skupinaObjektu", data.SkupinaObjektu);
                    AddAttribute(groupElement, "obsahovaCast", data.ObsahovaCast);
                }
                if (groupVisibility != null && groupVisibility.TryGetValue(name, out var visible))
                    groupElement.Add(new XAttribute("visible", visible));
                foreach (var element in group.GetElementGroups().OfType<DtmElement>())
                    groupElement.Add(WriteElement(element));
                root.Add(groupElement);
            }
            return new XDocument(root);
        }

        static void AddAttribute(XElement element, string name, string value)
        {
            if (value != null) element.Add(new XAttribute(name, value));
        }

        static XElement WriteElement(DtmElement element)
        {
            var result = new XElement("Element",
                new XAttribute("zapis", element.ZapisObjektu.ToString()),
                new XAttribute("deleted", element.IsDeleted));
            if (element.SchemaAttributes != null)
            {
                element.SchemaAttributes.SynchronizeLegacyValues();
                foreach (var (path, value) in element.SchemaAttributes.Values)
                    result.Add(new XElement("Attr", new XAttribute("path", path), value ?? ""));
            }
            result.Add(new XElement("Geometry", (element.Geometry?.Geometries ?? Array.Empty<IDtmGeometry>()).Select(WriteGeometry)));
            if (element.ValidationOriginal != null)
                result.Add(new XElement("Original",
                    new XAttribute("level", element.ValidationOriginal.Level),
                    element.ValidationOriginal.Geometries.Select(WriteGeometry)));
            return result;
        }

        public static DtmMain Load(XDocument document, out Dictionary<string, bool> groupVisibility)
        {
            var root = document.Root;
            if (root == null || root.Name != "GeoCadDtm") throw new ProjectFileException("Projekt neobsahuje data DTM.");
            if ((int?)root.Attribute("version") > Version) throw new ProjectFileException("Data DTM byla uložena novější verzí aplikace.");
            var main = new DtmMain();
            groupVisibility = new Dictionary<string, bool>();
            var vydej = root.Element("UdajeOVydeji");
            if (vydej != null)
                main.UdajeOVydeji = new DtmUdajeOVydeji
                {
                    DatumPlatnosti = DateTime.Parse((string)vydej.Attribute("datumPlatnosti"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    TypDatoveSady = (int)vydej.Attribute("typDatoveSady"),
                    Polygon = vydej.Elements().Select(ReadGeometry).OfType<DtmPolygonGeometry>().FirstOrDefault()
                };
            var zmeny = root.Element("UdajeOZmenach");
            if (zmeny != null)
                main.UdajeOZmenach = new UdajeOZmenach { Polygon = zmeny.Elements().Select(ReadGeometry).OfType<DtmPolygonGeometry>().FirstOrDefault() };
            foreach (var map in root.Elements("IdenticalPoints").Elements("Map"))
                main.IndeticalPointsMapping[(string)map.Attribute("key")] = (string)map.Attribute("value");

            foreach (var groupElement in root.Elements("Group"))
            {
                var name = (string)groupElement.Attribute("name");
                var group = new DtmElementsGroup(name)
                {
                    ObjektovyTypNazev = (string)groupElement.Attribute("objektovyTypNazev"),
                    CodeBase = (string)groupElement.Attribute("codeBase"),
                    CodeSuffix = (string)groupElement.Attribute("codeSuffix"),
                    KategorieObjektu = (string)groupElement.Attribute("kategorieObjektu"),
                    SkupinaObjektu = (string)groupElement.Attribute("skupinaObjektu"),
                    ObsahovaCast = (string)groupElement.Attribute("obsahovaCast")
                };
                main.AddElementGroup(name, group);
                if (groupElement.Attribute("visible") is { } visible)
                    groupVisibility[group.Name] = (bool)visible;
                foreach (var elementXml in groupElement.Elements("Element"))
                    group.AddElement(ReadElement(group.Name, elementXml));
            }
            main.IdAllocator = Math.Max(main.IdAllocator, (int?)root.Attribute("idAllocator") ?? 1);
            return main;
        }

        static DtmElement ReadElement(string groupName, XElement xml)
        {
            var element = DtmConfigurationSingleton.Instance.CreateType(groupName);
            var zapis = (string)xml.Attribute("zapis");
            element.ZapisObjektu = string.IsNullOrEmpty(zapis) ? 'i' : zapis[0];
            element.IsDeleted = (bool?)xml.Attribute("deleted") ?? false;
            element.SchemaAttributes?.Restore(xml.Elements("Attr").Select(a => new KeyValuePair<string, string>((string)a.Attribute("path"), a.Value)));
            element.Geometry = new DtmGeometryGroup { Geometries = (xml.Element("Geometry")?.Elements() ?? Enumerable.Empty<XElement>()).Select(ReadGeometry).ToList() };
            var original = xml.Element("Original");
            if (original != null)
                element.RestoreValidationOriginal(new DtmValidationSnapshot((int)original.Attribute("level"), original.Elements().Select(ReadGeometry).ToList()));
            return element;
        }

        static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

        static string Coordinates(IEnumerable<DtmPoint> points) =>
            points == null ? "" : string.Join(" ", points.Select(p => Number(p.X) + " " + Number(p.Y) + " " + Number(p.Z)));

        static List<DtmPoint> ReadCoordinates(string text)
        {
            var values = (text ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
                .Select(v => double.Parse(v, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
            if (values.Length % 3 != 0) throw new ProjectFileException("Neplatné souřadnice geometrie DTM.");
            var points = new List<DtmPoint>();
            for (var i = 0; i < values.Length; i += 3) points.Add(new DtmPoint { X = values[i], Y = values[i + 1], Z = values[i + 2] });
            return points;
        }

        static XElement Header(string name, IDtmGeometry geometry)
        {
            var element = new XElement(name, new XAttribute("srsDimension", geometry.SrsDimension));
            AddAttribute(element, "id", geometry.Id);
            AddAttribute(element, "srsName", geometry.SrsName);
            return element;
        }

        static T ReadHeader<T>(XElement element, T geometry) where T : IDtmGeometry
        {
            geometry.Id = (string)element.Attribute("id");
            geometry.SrsName = (string)element.Attribute("srsName");
            geometry.SrsDimension = (int?)element.Attribute("srsDimension") ?? 3;
            return geometry;
        }

        static XElement WriteGeometry(IDtmGeometry geometry)
        {
            switch (geometry)
            {
                case DtmPointGeometry point:
                    {
                        var element = Header("Point", point);
                        if (point.Point != null) element.Add(Coordinates(new[] { point.Point }));
                        return element;
                    }
                case DtmMultiCurveGeometry multi:
                    {
                        var element = Header("MultiCurve", multi);
                        if (multi.Members.Count > 0)
                            element.Add(multi.Members.Select(m => { var c = Header("Curve", m); c.Add(Coordinates(m.Points)); return c; }));
                        else
                            element.Add(new XElement("Points", Coordinates(multi.Points)));
                        return element;
                    }
                case DtmCurveGeometry curve:
                    {
                        var element = Header("Curve", curve);
                        element.Add(Coordinates(curve.Points));
                        return element;
                    }
                case DtmPolygonGeometry polygon:
                    {
                        var element = Header(polygon is DtmSurfaceGeometry ? "Surface" : "Polygon", polygon);
                        element.Add(new XElement("Exterior", Coordinates(polygon.Points)));
                        element.Add(polygon.InteriorRings.Select(r => new XElement("Interior", Coordinates(r))));
                        return element;
                    }
                default:
                    throw new ProjectFileException("Nepodporovaný typ geometrie DTM: " + geometry?.GetType().Name);
            }
        }

        static IDtmGeometry ReadGeometry(XElement element)
        {
            switch (element.Name.LocalName)
            {
                case "Point":
                    {
                        var point = ReadHeader(element, new DtmPointGeometry());
                        point.Point = ReadCoordinates(element.Value).FirstOrDefault();
                        return point;
                    }
                case "MultiCurve":
                    {
                        var multi = ReadHeader(element, new DtmMultiCurveGeometry());
                        foreach (var member in element.Elements("Curve"))
                        {
                            var curve = ReadHeader(member, new DtmCurveGeometry());
                            curve.Points = ReadCoordinates(member.Value);
                            multi.Members.Add(curve);
                        }
                        multi.Points = multi.Members.Count > 0 ? multi.Members[0].Points : ReadCoordinates(element.Element("Points")?.Value);
                        return multi;
                    }
                case "Curve":
                    {
                        var curve = ReadHeader(element, new DtmCurveGeometry());
                        curve.Points = ReadCoordinates(element.Value);
                        return curve;
                    }
                case "Surface":
                case "Polygon":
                    {
                        var polygon = element.Name.LocalName == "Surface" ? ReadHeader(element, new DtmSurfaceGeometry()) : ReadHeader(element, new DtmPolygonGeometry());
                        polygon.Points = ReadCoordinates(element.Element("Exterior")?.Value);
                        polygon.InteriorRings = element.Elements("Interior").Select(r => ReadCoordinates(r.Value)).ToList();
                        return polygon;
                    }
                default:
                    throw new ProjectFileException("Nepodporovaná geometrie DTM: " + element.Name.LocalName);
            }
        }
    }
}

using CAD.DTM.Configuration;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using CAD.DTM.Elements;

namespace CAD.DTM
{
    public class DtmMain
    : IDtmMain
    {
        readonly IDictionary<string, IDtmElementsGroup> _groups = new Dictionary<string, IDtmElementsGroup>();
        int _idAllocator = 1;

        public DtmMain()
        {
            IndeticalPointsMapping = new Dictionary<string, string>();
        }
        public void AddElementGroup(string elementType, IDtmElementsGroup group)
        {
            elementType = DtmSchema.CanonicalName(elementType);
            _groups.Add(elementType, group);
        }

        public IDtmElementsGroup getElementsGroup(string elementType)
        {
            elementType = DtmSchema.CanonicalName(elementType);
            _groups.TryGetValue(elementType, out var group);
            return group;
        }

        public IEnumerable<KeyValuePair<string, IDtmElementsGroup>> GetElementGroups()
        {
            return _groups.AsEnumerable();
        }

        public void AddElementIfNotExist(string groupName, IDtmElement dtmElementGetDtmElement)
        {
            groupName = DtmSchema.CanonicalName(groupName);
            if (!_groups.ContainsKey(groupName))
            {
                var group = DtmConfigurationSingleton.Instance.CreateGroup(groupName);
                _groups[groupName] = group;
            }
            _groups[groupName].AddElementIfNotExist(dtmElementGetDtmElement, this);
        }

        public string AllocateUniqueId(string name)
        {
            var suffix = DtmConfigurationSingleton.Instance.ElementSetting.TryGetValue(name, out var option) ? option.CodeSuffix ?? name : name;
            var used = new HashSet<string>(_groups.Values.SelectMany(g => g.GetElementGroups())
                .SelectMany(e => e.Geometry?.Geometries ?? Array.Empty<IDtmGeometry>())
                .SelectMany(g => g is DtmMultiCurveGeometry multi ? multi.Curves.Cast<IDtmGeometry>().Prepend(g) : new[] { g })
                .Select(g => g.Id));
            string id;
            do { id = $"ID{_idAllocator++}_{suffix}"; } while (used.Contains(id));
            return id;
        }

        /// <summary>Next candidate of <see cref="AllocateUniqueId"/>, kept in a project file.</summary>
        internal int IdAllocator
        {
            get => _idAllocator;
            set => _idAllocator = value;
        }

        public DtmUdajeOVydeji UdajeOVydeji { get; set; }
        public UdajeOZmenach UdajeOZmenach { get; set; }
        public Dictionary<string, string> IndeticalPointsMapping { get; set; }
        public DtmIdentickyBodElement GetIdentickyBod(string cislo, bool referencni)
        {
            var identickeBody = getElementsGroup("IdentickyBod");
            if (identickeBody == null)
                return null;
            var point = identickeBody.GetElementGroups().First(n =>
            {
                var p = n as DtmIdentickyBodElement;
                return p.IsReferencePoint == referencni && !p.IsDeleted && cislo == p.CisloBodu;
            });
            return (DtmIdentickyBodElement)point;
        }


        public bool Import(DtmImportCtx ctx)
        {
            try
            {
                var importer = new DtmImporter(this);
                importer.ParseFile(ctx.FileName);
                //((DtmElementsGroup)_groups["IdentickyBod"]).Save();
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.StackTrace, ex.Message, MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }

        public bool Export(DtmExportCtx ctx)
        {
            try
            {
                var importer = new DtmExporter(this);
                importer.CreateFile(ctx);
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, ex.Message, MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }
        public IList<IDtmElement> ImportPoints(DtmImportPointsCtx ctx)
        {
            var points = new List<IDtmElement>();
            var lines = File.ReadAllLines(ctx.FileName);
            foreach (var line in lines)
            {
                var lineT = line.Trim();
                var items = Regex.Split(lineT, @"\s{1,}");
                if (items.Length != 4)
                    throw new ArgumentOutOfRangeException($"File must contains only for columns. But the number of columns is {items.Length}.");
                var element = DtmConfigurationSingleton.Instance.CreateType(ctx.PointTypeSelected);
                element.Geometry = new DtmGeometryGroup
                {
                    Geometries = new List<IDtmGeometry> { new DtmPointGeometry { Point = new DtmPoint("-" + items[1], "-" + items[2], items[3]) } }
                };
                ((DtmBodBaseElement)element).CisloBodu = items[0];
                AddElementIfNotExist(ctx.PointTypeSelected, element);
                points.Add(element);
            }
            return points;
        }
    }
}

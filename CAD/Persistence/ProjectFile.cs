using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using CAD.Canvas;
using CAD.Canvas.Layers;
using CAD.DTM;

namespace CAD.Persistence
{
    /// <summary>
    /// GeoCAD project file (*.gcad): a ZIP container with
    /// <list type="bullet">
    /// <item>manifest.json – format version and the order and state of the layers,</item>
    /// <item>layers.bin – drawing layers and the VFK layer with complete VFK data (<see cref="ObjectGraphSerializer"/>),</item>
    /// <item>dtm.xml – complete DTM data (<see cref="DtmProjectSerializer"/>).</item>
    /// </list>
    /// </summary>
    internal static class ProjectFile
    {
        public const int FormatVersion = 1;
        const string FormatName = "GeoCAD project";
        const string ManifestEntry = "manifest.json";
        const string LayersEntry = "layers.bin";
        const string DtmEntry = "dtm.xml";

        sealed class Manifest
        {
            public string Format { get; set; }
            public int Version { get; set; }
            public DateTime Saved { get; set; }
            public int ActiveLayer { get; set; }
            public List<LayerEntry> Layers { get; set; } = new List<LayerEntry>();
        }

        sealed class LayerEntry
        {
            /// <summary>"graph" (index into layers.bin) or "dtm".</summary>
            public string Kind { get; set; }
            public int Index { get; set; }
            public bool Visible { get; set; } = true;
            public bool Enabled { get; set; } = true;
        }

        public sealed class Content
        {
            public List<ICanvasLayer> Layers { get; } = new List<ICanvasLayer>();
            public ICanvasLayer ActiveLayer { get; set; }
            public DtmMain DtmMain { get; set; }
            public DtmDrawingLayerMain DtmLayer { get; set; }
            public VFKDrawingLayerMain VfkLayer { get; set; }
        }

        static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = true };

        public static void Save(string fileName, IReadOnlyList<ICanvasLayer> layers, ICanvasLayer activeLayer, DtmMain dtmMain)
        {
            var manifest = new Manifest { Format = FormatName, Version = FormatVersion, Saved = DateTime.Now };
            var graphLayers = new List<ICanvasLayer>();
            DtmDrawingLayerMain dtmLayer = null;
            foreach (var layer in layers)
            {
                if (layer is DtmDrawingLayerMain dtm)
                {
                    dtmLayer = dtm;
                    manifest.Layers.Add(new LayerEntry { Kind = "dtm", Visible = dtm.Visible, Enabled = dtm.Enabled });
                }
                else if (layer.GetType().IsSerializable)
                {
                    manifest.Layers.Add(new LayerEntry { Kind = "graph", Index = graphLayers.Count, Visible = layer.Visible, Enabled = layer.Enabled });
                    graphLayers.Add(layer);
                }
                else continue;
                if (ReferenceEquals(layer, activeLayer)) manifest.ActiveLayer = manifest.Layers.Count - 1;
            }

            // Write next to the target and replace it only when everything succeeded: a failed save never destroys the previous file.
            var directory = Path.GetDirectoryName(Path.GetFullPath(fileName));
            var temp = Path.Combine(directory, "." + Path.GetFileName(fileName) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    using (var entry = zip.CreateEntry(ManifestEntry).Open())
                        JsonSerializer.Serialize(entry, manifest, JsonOptions);
                    using (var entry = zip.CreateEntry(LayersEntry).Open())
                        ObjectGraphSerializer.Serialize(entry, graphLayers);
                    if (dtmMain != null)
                        using (var entry = zip.CreateEntry(DtmEntry).Open())
                            DtmProjectSerializer.Save(dtmMain, dtmLayer?.GroupVisibility).Save(entry);
                }
                File.Move(temp, fileName, true);
            }
            catch (Exception ex) when (ex is not ProjectFileException)
            {
                throw new ProjectFileException("Projekt se nepodařilo uložit: " + ex.Message, ex);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        public static Content Load(string fileName)
        {
            try
            {
                using var stream = new FileStream(fileName, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!IsZip(stream))
                    throw new ProjectFileException("Soubor je ve starém binárním formátu (BinaryFormatter), který aktuální verze aplikace nedokáže načíst. Naimportujte data znovu (VFK/DTM) a projekt uložte.");
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
                var manifestEntry = zip.GetEntry(ManifestEntry) ?? throw new ProjectFileException("Soubor není projekt GeoCAD.");
                Manifest manifest;
                using (var entry = manifestEntry.Open())
                    manifest = JsonSerializer.Deserialize<Manifest>(entry, JsonOptions);
                if (manifest?.Format != FormatName) throw new ProjectFileException("Soubor není projekt GeoCAD.");
                if (manifest.Version > FormatVersion) throw new ProjectFileException("Projekt byl uložen novější verzí aplikace.");

                var graphLayers = new List<ICanvasLayer>();
                var layersEntry = zip.GetEntry(LayersEntry);
                if (layersEntry != null)
                    using (var entry = layersEntry.Open())
                        graphLayers = ObjectGraphSerializer.Deserialize(entry) as List<ICanvasLayer> ?? throw new ProjectFileException("Poškozená data vrstev.");

                var content = new Content();
                Dictionary<string, bool> groupVisibility = null;
                var dtmEntry = zip.GetEntry(DtmEntry);
                if (dtmEntry != null)
                    using (var entry = dtmEntry.Open())
                        content.DtmMain = DtmProjectSerializer.Load(XDocument.Load(entry), out groupVisibility);

                foreach (var item in manifest.Layers)
                {
                    ICanvasLayer layer;
                    if (item.Kind == "dtm")
                    {
                        if (content.DtmMain == null) continue;
                        content.DtmLayer = new DtmDrawingLayerMain(content.DtmMain);
                        content.DtmLayer.RestoreGroupVisibility(groupVisibility);
                        layer = content.DtmLayer;
                    }
                    else if (item.Kind == "graph" && item.Index >= 0 && item.Index < graphLayers.Count && graphLayers[item.Index] != null)
                        layer = graphLayers[item.Index];
                    else continue;
                    layer.Visible = item.Visible;
                    layer.Enabled = item.Enabled;
                    if (layer is VFKDrawingLayerMain vfk) content.VfkLayer = vfk;
                    if (manifest.Layers.IndexOf(item) == manifest.ActiveLayer) content.ActiveLayer = layer;
                    content.Layers.Add(layer);
                }
                return content;
            }
            catch (Exception ex) when (ex is not ProjectFileException)
            {
                throw new ProjectFileException("Projekt se nepodařilo načíst: " + ex.Message, ex);
            }
        }

        static bool IsZip(Stream stream)
        {
            var header = new byte[4];
            var read = stream.Read(header, 0, header.Length);
            stream.Position = 0;
            return read == 4 && header[0] == (byte)'P' && header[1] == (byte)'K' && header[2] == 3 && header[3] == 4;
        }
    }
}

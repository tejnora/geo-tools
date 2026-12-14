using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using CAD.Canvas;
using CAD.Canvas.DrawTools;
using CAD.Canvas.Layers;
using CAD.DTM;
using CAD.DTM.Configuration;
using CAD.DTM.Elements;
using CAD.Persistence;
using CAD.VFK;
using GeoBase;
using GeoBase.Utils;
using NUnit.Framework;
using VFK;

namespace CAD.DtmTests;

[TestFixture, Apartment(ApartmentState.STA)]
public class ProjectFileTests
{
    string _directory;

    [OneTimeSetUp]
    public void DisableUserSettings() => SingletonsBase.Registry.SuppressRegistry = true;

    [SetUp]
    public void CreateDirectory()
    {
        _directory = Path.Combine(Path.GetTempPath(), "GeoCadProjectTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void DeleteDirectory()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    static string Sample(string name) => Path.Combine(TestContext.CurrentContext.TestDirectory, "Samples", name);

    static string VfkSample(string name) =>
        Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", name));

    static string Dump(DtmMain main, IReadOnlyDictionary<string, bool> visibility = null) => DtmProjectSerializer.Save(main, visibility).ToString();

    static byte[] Graph(object root)
    {
        using var stream = new MemoryStream();
        ObjectGraphSerializer.Serialize(stream, root);
        return stream.ToArray();
    }

    static DataModel ImportDtm(string sample)
    {
        var model = new DataModel();
        Assert.That(model.ImportDtm(new DtmImportCtx { FileName = Sample(sample) }), Is.True);
        return model;
    }

    [TestCase("vydej_zps_ref_jvf_1_5.jvf.xml")]
    [TestCase("jvf1502_ukazkaZPS.jvf.xml")]
    [TestCase("jvf1502_ukazka_DI.jvf.xml")]
    [TestCase("jvf1502_ukazka_TI.jvf.xml")]
    [TestCase("SUBJ-00006299_CZ053_00003.jvf.xml")]
    public void DtmStateSurvivesSaveAndLoad(string sample)
    {
        var model = ImportDtm(sample);
        var main = model.DtmMain;
        var records = main.GetElementGroups().SelectMany(g => g.Value.GetElementGroups()).Cast<DtmElement>().ToList();

        // Edits: a deleted record, a moved vertex and a changed attribute of other records, a new point.
        records[0].IsDeleted = true;
        if (records.Count > 1)
        {
            var geometry = records[1].Geometry.Geometries[0];
            var point = geometry switch
            {
                DtmPointGeometry p => p.Point,
                DtmCurveGeometry c => c.Points[0],
                DtmPolygonGeometry p => p.Points[0],
                _ => null
            };
            if (point != null) point.X += 1.25;
        }
        var edited = records.Skip(2).FirstOrDefault(r => r.SchemaAttributes != null);
        edited?.SchemaAttributes.SetText("SpolecneAtributyVsechObjektu/PopisObjektu", "upraveno v projektu");
        var newPoint = DtmConfigurationSingleton.Instance.CreateType("PodrobnyBodZPS");
        newPoint.SchemaAttributes.SetText("CisloBodu", "4711");
        newPoint.Geometry = new DtmGeometryGroup { Geometries = new List<IDtmGeometry> { new DtmPointGeometry { Point = new DtmPoint { X = -1034180.123456789, Y = -628690.5, Z = 268.5 } } } };
        main.AddElementIfNotExist("PodrobnyBodZPS", newPoint);
        var dtmLayer = model.Layers.OfType<DtmDrawingLayerMain>().Single();
        var hiddenGroup = main.GetElementGroups().First().Key;
        dtmLayer.RestoreGroupVisibility(new Dictionary<string, bool> { [hiddenGroup] = false });

        var file = Path.Combine(_directory, "dtm.gcad");
        model.Save(file);
        Assert.That(model.IsDirty, Is.False);

        var loaded = new DataModel();
        loaded.Load(file);
        var loadedLayer = loaded.Layers.OfType<DtmDrawingLayerMain>().Single();
        Assert.That(Dump(loaded.DtmMain), Is.EqualTo(Dump(main)));
        Assert.That(loadedLayer.GroupVisibility[hiddenGroup], Is.False);
        Assert.That(loaded.DtmMain.IdAllocator, Is.EqualTo(main.IdAllocator));
        Assert.That(loaded.DtmMain.AllocateUniqueId("PodrobnyBodZPS"), Is.EqualTo(main.AllocateUniqueId("PodrobnyBodZPS")));
        var loadedRecords = loaded.DtmMain.GetElementGroups().SelectMany(g => g.Value.GetElementGroups()).Cast<DtmElement>().ToList();
        var savedRecords = main.GetElementGroups().SelectMany(g => g.Value.GetElementGroups()).Cast<DtmElement>().ToList();
        Assert.That(loadedRecords.Select(r => r.GetType()), Is.EqualTo(savedRecords.Select(r => r.GetType())));
        Assert.That(((DtmBodBaseElement)loadedRecords[savedRecords.IndexOf(newPoint)]).CisloBodu, Is.EqualTo("4711"));
        Assert.That(loadedRecords.Count(r => r.ValidationOriginal != null), Is.EqualTo(records.Count(r => r.ValidationOriginal != null)));

        // Deleted records are kept (exported as deletions) but not drawn.
        var drawn = loadedLayer.LayersInDrawOrder.SelectMany(l => l.Objects).Count();
        Assert.That(drawn, Is.EqualTo(loadedRecords.Count(r => !r.IsDeleted)));
        Assert.That(loadedLayer.FindObject(loadedRecords[0]), Is.Null);
    }

    [Test]
    public void DtmValidationGivesTheSameResultAfterLoad()
    {
        var model = ImportDtm("vydej_zps_ref_jvf_1_5.jvf.xml");
        var record = model.DtmMain.GetElementGroups().SelectMany(g => g.Value.GetElementGroups()).Cast<DtmElement>().First(e => e.ElementType == DtmElementType.Linie);
        ((DtmCurveGeometry)record.Geometry.Geometries[0]).Points[0].X += 3;
        var file = Path.Combine(_directory, "validation.gcad");
        model.Save(file);
        var loaded = new DataModel();
        loaded.Load(file);
        static IEnumerable<string> Flatten(CAD.DTM.Validation.DtmRuleResult rule) =>
            rule.Issues.Select(i => rule.Code + " " + rule.Status + " " + i).Prepend(rule.Code + " " + rule.Status).Concat(rule.SubResults.SelectMany(Flatten));
        string Messages(DtmMain main) => string.Join("\n", new CAD.DTM.Validation.DtmValidator(main, null).Validate().Rules.SelectMany(Flatten));
        Assert.That(Messages(loaded.DtmMain), Is.EqualTo(Messages(model.DtmMain)));
    }

    [TestCase("Examples/Vfk/121_184_46199329010.VFK", VFKMain.StavData.Pritomnoust)]
    [TestCase("Examples/Vfk/121_184_46199329010.VFK", VFKMain.StavData.Budoucnost)]
    [TestCase("CAD/TestFiles/Ref/020_1069im.vfk", VFKMain.StavData.Budoucnost)]
    [TestCase("CAD/TestFiles/Ref/Cary_HraniceParcely.vfk", VFKMain.StavData.Pritomnoust)]
    public void VfkStateSurvivesSaveAndLoad(string sample, VFKMain.StavData stav)
    {
        var path = VfkSample(sample);
        Assume.That(File.Exists(path), path);
        var model = new DataModel();
        var context = new VFKDataContext { FileName = path, AuthorName = "Autor", Obec = "Obec", CisloZPMZ = 123 };
        context.CilImportuEntrie = ((IEnumerable<VFKDataContext.CilImportuEntry>)context.CilImportuEntries.SourceCollection).First(e => e.StavData == stav);
        var main = new VFKMain(context, model);
        new VFKReader(main, new global::VFK.GUI.ImportInfoDialogContext(main)).parseFile(path);
        model.AttachImportedVfk(main);
        var vfkLayer = model.Layers.OfType<VFKDrawingLayerMain>().Single();
        vfkLayer.ViewPointEnable = false;

        var file = Path.Combine(_directory, "vfk.gcad");
        model.Save(file);
        var loaded = new DataModel();
        loaded.Load(file);

        Assert.That(loaded.VfkMain, Is.Not.Null);
        Assert.That(loaded.VfkMain.Model, Is.SameAs(loaded));
        Assert.That(Graph(loaded.VfkMain), Is.EqualTo(Graph(main)), "complete VFK data");
        var loadedLayer = loaded.Layers.OfType<VFKDrawingLayerMain>().Single();
        Assert.That(loadedLayer.ViewPointEnable, Is.False);
        Assert.That(loadedLayer.VFKActivePoints.Count, Is.EqualTo(vfkLayer.VFKActivePoints.Count));
        Assert.That(loaded.VfkMain.VFKPARTable.Items.Count, Is.EqualTo(main.VFKPARTable.Items.Count));
        Assert.That(loaded.VfkMain.ParcelContext.ParcelNode.Count, Is.EqualTo(main.ParcelContext.ParcelNode.Count));
        var loadedContext = loaded.VfkMain.VFKDataContext;
        Assert.That(loadedContext.AuthorName, Is.EqualTo("Autor"));
        Assert.That(loadedContext.CisloZPMZ, Is.EqualTo(123u));
        Assert.That(loadedContext.CilImportuEntrie.StavData, Is.EqualTo(stav));
        Assert.That(((IEnumerable<VFKDataContext.CilImportuEntry>)loadedContext.CilImportuEntries.SourceCollection), Does.Contain(loadedContext.CilImportuEntrie));
    }

    [Test]
    public void DrawingObjectsSurviveSaveAndLoad()
    {
        var model = new DataModel();
        var layer = (DrawingLayer)model.Layers[0];
        layer.Width = 0.0123456789;
        layer.Color = Color.Red;
        model.AddObject(layer, new Line(new UnitPoint(1, 2), new UnitPoint(3, 4), 0.002f, Color.Yellow));
        model.AddObject(layer, new TextBox { Text = "popis", P1 = new UnitPoint(5, 6) });
        var file = Path.Combine(_directory, "drawing.gcad");
        model.Save(file);

        var loaded = new DataModel();
        loaded.Load(file);
        var loadedLayer = (DrawingLayer)loaded.Layers.Single();
        Assert.That(loadedLayer.Width, Is.EqualTo(0.0123456789));
        Assert.That(loadedLayer.Color.ToArgb(), Is.EqualTo(Color.Red.ToArgb()));
        var objects = loadedLayer.Objects.ToList();
        Assert.That(objects.Select(o => o.GetType()), Is.EqualTo(new[] { typeof(Line), typeof(TextBox) }));
        Assert.That(((Line)objects[0]).P2, Is.EqualTo(new UnitPoint(3, 4)));
        Assert.That(((DrawObjectBase)objects[0]).Layer, Is.SameAs(loadedLayer));
        var text = (TextBox)objects[1];
        Assert.That(text.Text, Is.EqualTo("popis"));
        Assert.That(text.FontFamily, Is.Not.Null);
        Assert.That(loaded.IsDirty, Is.False);
        Assert.That(loaded.ActiveLayer, Is.SameAs(loadedLayer));
    }

    [Test]
    public void FailedSaveKeepsThePreviousFile()
    {
        var file = Path.Combine(_directory, "keep.gcad");
        new DataModel().Save(file);
        var before = File.ReadAllBytes(file);
        var model = new DataModel();
        model.AddObject(model.Layers[0], new Line(new UnitPoint(0, 0), new UnitPoint(1, 1), 0.001f, Color.White));
        // A type the reader would refuse is refused already when saving.
        model.Layers[0].AddObject(new UnserializableObject());
        Assert.Throws<ProjectFileException>(() => model.Save(file));
        Assert.That(File.ReadAllBytes(file), Is.EqualTo(before));
        Assert.That(Directory.GetFiles(_directory), Has.Length.EqualTo(1));
    }

    [Test]
    public void OldBinaryFormatAndForeignFilesAreRejectedWithoutChangingTheModel()
    {
        var file = Path.Combine(_directory, "old.gcad");
        File.WriteAllBytes(file, new byte[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 255, 255, 255, 255 });
        var model = new DataModel();
        var layer = model.Layers[0];
        var ex = Assert.Throws<ProjectFileException>(() => model.Load(file));
        Assert.That(ex.Message, Does.Contain("starém binárním formátu"));
        Assert.That(model.Layers.Single(), Is.SameAs(layer));
    }

    [Test]
    public void GraphReaderRefusesTypesOutsideTheApplication()
    {
        Assert.Throws<ProjectFileException>(() => ObjectGraphSerializer.Serialize(new MemoryStream(), new List<object> { new Uri("http://example.com") }));
        // A file naming a foreign type (System.IO.FileInfo) is refused before anything is created.
        Assert.Throws<ProjectFileException>(() => ObjectGraphSerializer.Deserialize(new MemoryStream(Forge())));
    }

    static byte[] Forge()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("GCAD-GRAPH");
        writer.Write(1);
        writer.Write((byte)7); // object
        writer.Write(-1);
        writer.Write((byte)0); // named type
        writer.Write(typeof(FileInfo).Assembly.GetName().Name);
        writer.Write(typeof(FileInfo).FullName);
        writer.Flush();
        return stream.ToArray();
    }

    sealed class UnserializableObject : Line
    {
    }
}

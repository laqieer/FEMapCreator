using FE_Map_Creator.Generation;
using FE_Map_Creator.Gui.Assets;
using FE_Map_Creator.Gui.Models;

namespace FE_Map_Creator.Gui.Tests;

[TestClass]
public sealed class BundledAssetCatalogTests
{
  [TestMethod]
  public void CatalogContainsEveryPairedRepositoryTileset()
  {
    Bundled_Asset_Catalog catalog = new Bundled_Asset_Catalog();

    Assert.HasCount(41, catalog.Tilesets);
    Assert.IsNotNull(catalog.find("01020304"));
    Assert.IsNotNull(catalog.find("FE6 - Fields - 01020304.png"));
    Assert.IsNull(catalog.find("Fields"));
    Assert.AreEqual("Plains", catalog.Terrains[1].Name);
  }

  [TestMethod]
  public void BundledFieldsTilesetLoadsImageWeightsAndTerrainMetadata()
  {
    Bundled_Asset_Catalog catalog = new Bundled_Asset_Catalog();
    Bundled_Tileset_Descriptor descriptor =
      catalog.find("FE6 - Fields - 01020304")
      ?? throw new AssertFailedException("Fields tileset was not found.");

    using Bundled_Tileset tileset = descriptor.load();

    Assert.IsGreaterThan(0, tileset.Tile_Count);
    Assert.AreEqual(0, tileset.Image.PixelSize.Width % 16);
    Assert.IsNotEmpty(tileset.Generation_Data.generation_data);
    Assert.IsNotNull(tileset.Metadata);
    Assert.AreEqual("FE6 - Fields - 01020304", tileset.Metadata.Graphic_Name);

    Bundled_Tileset_Descriptor fe8_fields_desc =
      catalog.find("FE8 - Fields - 01000203")
      ?? throw new AssertFailedException("FE8 Fields tileset was not found.");
    using Bundled_Tileset fe8_fields = fe8_fields_desc.load();
    Assert.AreEqual(80, fe8_fields.Metadata.Id);
    Assert.AreEqual("FE8 - Fields - 01000203", fe8_fields.Metadata.Graphic_Name);

    Bundled_Tileset_Descriptor fe8_fort_desc =
      catalog.find("FE8 - Fort - 3c003d3e")
      ?? throw new AssertFailedException("FE8 Fort tileset was not found.");
    using Bundled_Tileset fe8_fort = fe8_fort_desc.load();
    Assert.AreEqual(84, fe8_fort.Metadata.Id);
    Assert.AreEqual("FE8 - Fort - 3c003d3e", fe8_fort.Metadata.Graphic_Name);
  }

  [TestMethod]
  public void TerrainGroupsConstrainGenerationAndValidation()
  {
    Bundled_Asset_Catalog catalog = new Bundled_Asset_Catalog();
    Bundled_Tileset_Descriptor castle_desc =
      catalog.find("FE8 - Castle - 1800481a")
      ?? throw new AssertFailedException("FE8 Castle tileset was not found.");
    using Bundled_Tileset castle = castle_desc.load();

    Map_Job_Spec spec = new Map_Job_Spec
    {
      Width = 6,
      Height = 5,
      TerrainGroups = new System.Collections.Generic.Dictionary<string, int[]>
      {
        ["100"] = new[] { 26, 57 },
        ["101"] = new[] { 33, 97 },
      },
      Terrain = new[]
      {
        new[] { 100, 100, 100, 100, 100, 100 },
        new[] { 100, 100, 100, 100, 100, 100 },
        new[] { 100,  23,  23,  23,  23, 100 },
        new[] { 100,  23, -101, 23,  23, 100 },
        new[] { 100, 100, 100, 100, 100, 100 },
      },
    };
    spec.validate();
    Map_State state = new Map_State(
      new int[6, 5],
      new bool[6, 5],
      new bool[6, 5],
      spec.terrain_array(6, 5),
      spec.terrain_groups());

    Map_Generation_Engine engine =
      new Map_Generation_Engine(castle.Generation_Data, castle.Metadata);
    Map_Generation_Result generated = engine.generate(
      state,
      new Map_Generation_Options
      {
        Algorithm = Map_Generation_Algorithm.Experimental_Constraint,
        Experimental_Enable_Branch_Arc_Consistency = true,
        Seed = 42,
      });

    Assert.AreEqual(0, generated.Unresolved_Tile_Count);
    Map_Validation_Result validated = Map_Constraint_Validator.validate(
      state.Tiles,
      castle.Generation_Data,
      castle.Metadata,
      state.Terrain,
      Map_Generation_Algorithm.Experimental_Constraint,
      state.Terrain_Groups);
    Assert.IsTrue(validated.Is_Valid, string.Join("; ", validated.Errors));
  }

  [TestMethod]
  public void BundledFieldsDataGeneratesAnEditorMap()
  {
    Bundled_Asset_Catalog catalog = new Bundled_Asset_Catalog();
    Bundled_Tileset_Descriptor descriptor =
      catalog.find("FE6 - Fields - 01020304")
      ?? throw new AssertFailedException("Fields tileset was not found.");
    using Bundled_Tileset tileset = descriptor.load();
    Editor_Session session = new Editor_Session(8, 6);
    Map_Generation_Engine engine =
      new Map_Generation_Engine(tileset.Generation_Data, tileset.Metadata);

    Map_Generation_Result result = engine.generate(
      session.create_map_state(),
      new Map_Generation_Options
      {
        Algorithm = Map_Generation_Algorithm.Legacy,
        Depth = 1,
        Seed = 12345,
      });

    int drawn = 0;
    foreach (bool value in session.Drawn)
    {
      if (value)
        ++drawn;
    }
    Assert.AreEqual(12345, result.Seed);
    Assert.IsGreaterThan(0, drawn);
  }

  [TestMethod]
  public void EveryBundledTilesetLoadsAsACompleteEditorAsset()
  {
    Bundled_Asset_Catalog catalog = new Bundled_Asset_Catalog();

    foreach (Bundled_Tileset_Descriptor descriptor in catalog.Tilesets)
    {
      using Bundled_Tileset tileset = descriptor.load();
      Assert.IsGreaterThan(0, tileset.Tile_Count, descriptor.Name);
      Assert.AreEqual(0, tileset.Image.PixelSize.Width % 16, descriptor.Name);
      Assert.AreEqual(0, tileset.Image.PixelSize.Height % 16, descriptor.Name);
      Assert.IsNotEmpty(tileset.Generation_Data.generation_data, descriptor.Name);
      Assert.IsNotNull(tileset.Metadata, descriptor.Name);
    }
  }
}

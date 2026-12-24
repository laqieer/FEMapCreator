using System;
using System.Collections.Generic;
using FE_Map_Creator.Generation;
using FE_Map_Creator.Gui.Assets;

namespace FE_Map_Creator.Gui.Tests;

[TestClass]
public sealed class VisualRuleRefinementTests
{
  [TestMethod]
  public void VisualRuleRefinementDefaultsToFalseAndPreservesBaselineOutput()
  {
    Assert.IsFalse(new Map_Generation_Options().Enable_Visual_Rule_Refinement);
    Assert.IsFalse(new Map_Repair_Options().Enable_Visual_Rule_Refinement);
    Assert.IsNull(new Map_Job_Spec().EnableVisualRuleRefinement);

    Bundled_Asset_Catalog catalog = new Bundled_Asset_Catalog();
    using Bundled_Tileset castle = catalog.find("FE8 - Castle - 1800481a")!.load();
    Map_Generation_Engine engine = new Map_Generation_Engine(castle.Generation_Data, castle.Metadata);

    Map_State baseline = new Map_State(new int[12, 10], new bool[12, 10], new bool[12, 10], new int[12, 10]);
    Map_State explicit_off = new Map_State(new int[12, 10], new bool[12, 10], new bool[12, 10], new int[12, 10]);

    engine.generate(baseline, new Map_Generation_Options { Seed = 7 });
    engine.generate(explicit_off, new Map_Generation_Options { Seed = 7, Enable_Visual_Rule_Refinement = false });

    CollectionAssert.AreEqual(flatten(baseline.Tiles), flatten(explicit_off.Tiles));
  }

  [TestMethod]
  public void VisualRuleRefinementEliminatesUnbackedCastleShadowsAndRemainsValidAndDeterministic()
  {
    Bundled_Asset_Catalog catalog = new Bundled_Asset_Catalog();
    using Bundled_Tileset castle = catalog.find("FE8 - Castle - 1800481a")!.load();
    Map_Generation_Engine engine = new Map_Generation_Engine(castle.Generation_Data, castle.Metadata);

    Map_State off_state = new Map_State(new int[20, 15], new bool[20, 15], new bool[20, 15], new int[20, 15]);
    Map_State on_state_a = new Map_State(new int[20, 15], new bool[20, 15], new bool[20, 15], new int[20, 15]);
    Map_State on_state_b = new Map_State(new int[20, 15], new bool[20, 15], new bool[20, 15], new int[20, 15]);

    Map_Generation_Result off_res = engine.generate(
      off_state,
      new Map_Generation_Options { Seed = 7, Enable_Visual_Rule_Refinement = false });
    Map_Generation_Result on_res_a = engine.generate(
      on_state_a,
      new Map_Generation_Options { Seed = 7, Enable_Visual_Rule_Refinement = true });
    Map_Generation_Result on_res_b = engine.generate(
      on_state_b,
      new Map_Generation_Options { Seed = 7, Enable_Visual_Rule_Refinement = true });

    Assert.AreEqual(0, off_res.Unresolved_Tile_Count);
    Assert.AreEqual(0, on_res_a.Unresolved_Tile_Count);
    CollectionAssert.AreEqual(flatten(on_state_a.Tiles), flatten(on_state_b.Tiles));

    Map_Validation_Result validated = Map_Constraint_Validator.validate(
      on_state_a.Tiles,
      castle.Generation_Data,
      castle.Metadata,
      on_state_a.Terrain,
      Map_Generation_Algorithm.Experimental_Constraint);
    Assert.IsTrue(validated.Is_Valid, string.Join("; ", validated.Errors));

    int off_left_border_west_shadows = count_left_border_west_shadows(off_state.Tiles);
    int on_left_border_west_shadows = count_left_border_west_shadows(on_state_a.Tiles);
    Assert.IsGreaterThan(0, off_left_border_west_shadows, "Negative control must exhibit unbacked x=0 west shadows when disabled.");
    Assert.AreEqual(0, on_left_border_west_shadows, "Enabled refinement must eliminate unbacked x=0 west shadows.");
  }

  [TestMethod]
  public void VisualRuleRefinementSuppressesUnscriptedWeakWallsWhileHonoringExplicitConstraintAndLocks()
  {
    Bundled_Asset_Catalog catalog = new Bundled_Asset_Catalog();
    using Bundled_Tileset village = catalog.find("FE8 - Village - 0e000f10")!.load();
    Map_Generation_Engine engine = new Map_Generation_Engine(village.Generation_Data, village.Metadata);

    Map_State off_state = new Map_State(new int[20, 15], new bool[20, 15], new bool[20, 15], new int[20, 15]);
    Map_State on_state = new Map_State(new int[20, 15], new bool[20, 15], new bool[20, 15], new int[20, 15]);

    engine.generate(off_state, new Map_Generation_Options { Seed = 7, Enable_Visual_Rule_Refinement = false });
    engine.generate(on_state, new Map_Generation_Options { Seed = 7, Enable_Visual_Rule_Refinement = true });

    Assert.IsGreaterThan(
      0,
      count_terrain_tag(off_state.Tiles, village.Metadata.Terrain_Tags, 27),
      "Negative control must exhibit unrequested weak-wall tag 27 on seed 7.");
    Assert.AreEqual(
      0,
      count_terrain_tag(on_state.Tiles, village.Metadata.Terrain_Tags, 27),
      "Visual rule refinement must suppress unrequested weak-wall tag 27.");

    // Verify locked cells and explicit terrain constraints remain honored during repair across algorithms:
    foreach (Map_Generation_Algorithm algorithm in new[]
    {
      Map_Generation_Algorithm.Experimental_Constraint,
      Map_Generation_Algorithm.Experimental_Hybrid,
      Map_Generation_Algorithm.Legacy,
    })
    {
      int[,] tiles = (int[,]) on_state.Tiles.Clone();
      bool[,] drawn = (bool[,]) on_state.Drawn.Clone();
      bool[,] locked = new bool[20, 15];
      int[,] terrain = new int[20, 15];

      int locked_tile = tiles[3, 3];
      locked[3, 3] = true;
      tiles[5, 5] = 0;
      drawn[5, 5] = false;
      terrain[5, 5] = 2; // Road

      Map_State repair_state = new Map_State(tiles, drawn, locked, terrain);
      Map_Generation_Result repaired = engine.repair(
        repair_state,
        new Map_Repair_Options
        {
          Algorithm = algorithm,
          Radius = 1,
          Seed = 19,
          Enable_Visual_Rule_Refinement = true,
        });

      Assert.AreEqual(0, repaired.Unresolved_Tile_Count, algorithm.ToString());
      Assert.AreEqual(locked_tile, repair_state.Tiles[3, 3], algorithm.ToString());
      Assert.AreEqual(2, village.Metadata.Terrain_Tags[repair_state.Tiles[5, 5]], algorithm.ToString());
      Map_Validation_Result validated = Map_Constraint_Validator.validate(
        repair_state.Tiles,
        village.Generation_Data,
        village.Metadata,
        repair_state.Terrain,
        algorithm);
      Assert.IsTrue(validated.Is_Valid, $"{algorithm}: {string.Join("; ", validated.Errors)}");
    }
  }

  private static int[] flatten(int[,] grid)
  {
    int w = grid.GetLength(0);
    int h = grid.GetLength(1);
    int[] flat = new int[w * h];
    int k = 0;
    for (int y = 0; y < h; ++y)
    {
      for (int x = 0; x < w; ++x)
        flat[k++] = grid[x, y];
    }
    return flat;
  }

  private static int count_left_border_west_shadows(int[,] tiles)
  {
    HashSet<int> west_shadows = new HashSet<int> { 720, 723, 820 };
    int count = 0;
    for (int y = 0; y < tiles.GetLength(1); ++y)
    {
      if (west_shadows.Contains(tiles[0, y]))
        ++count;
    }
    return count;
  }

  private static int count_terrain_tag(int[,] tiles, IList<int> tags, int target_tag)
  {
    int count = 0;
    for (int y = 0; y < tiles.GetLength(1); ++y)
    {
      for (int x = 0; x < tiles.GetLength(0); ++x)
      {
        int t = tiles[x, y];
        if (t >= 0 && t < tags.Count && tags[t] == target_tag)
          ++count;
      }
    }
    return count;
  }
}

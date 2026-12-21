using FEXNA_Library;
using FE_Map_Creator.Generation;

namespace FE_Map_Creator.Tests;

[TestClass]
public sealed class MapConstraintValidatorTests
{
  [TestMethod]
  public void ValidatesMutualAdjacencyAndTerrain()
  {
    Tileset_Generation_Data data = create_data();
    Data_Tileset metadata = new Data_Tileset()
    {
      Terrain_Tags = new List<int>() { 0, 1, 2 }
    };
    int[,] tiles = new int[2, 1]
    {
      { 1 },
      { 2 }
    };
    int[,] terrain = new int[2, 1]
    {
      { 1 },
      { -1 }
    };

    Map_Validation_Result result = Map_Constraint_Validator.validate(
      tiles,
      data,
      metadata,
      terrain);

    Assert.IsTrue(result.Is_Valid);
    Assert.AreEqual(1, result.Checked_Adjacency_Count);
    Assert.AreEqual(0, result.Skipped_Zero_Cell_Count);
  }

  [TestMethod]
  public void ReportsInvalidAdjacencyAndTerrain()
  {
    Tileset_Generation_Data data = create_data();
    Data_Tileset metadata = new Data_Tileset()
    {
      Terrain_Tags = new List<int>() { 0, 1, 2 }
    };
    int[,] tiles = new int[2, 1]
    {
      { 2 },
      { 1 }
    };
    int[,] terrain = new int[2, 1]
    {
      { 1 },
      { 0 }
    };

    Map_Validation_Result result = Map_Constraint_Validator.validate(
      tiles,
      data,
      metadata,
      terrain);

    Assert.IsFalse(result.Is_Valid);
    Assert.IsTrue(result.Errors.Any(error => error.Contains("learned adjacency")));
    Assert.IsTrue(result.Errors.Any(error => error.Contains("violates constraint")));
  }

  [TestMethod]
  public void SkipsSerializedZeroCells()
  {
    int[,] tiles = new int[2, 1];

    Map_Validation_Result result = Map_Constraint_Validator.validate(
      tiles,
      create_data());

    Assert.IsTrue(result.Is_Valid);
    Assert.AreEqual(2, result.Skipped_Zero_Cell_Count);
    Assert.AreEqual(0, result.Checked_Adjacency_Count);
  }

  [TestMethod]
  public void ExperimentalValidationRequiresMutualAdjacency()
  {
    Tileset_Generation_Data data = create_data();
    data.generation_data[2].Valid_Tile_Priority[(byte) 4].Clear();
    int[,] tiles = new int[2, 1]
    {
      { 1 },
      { 2 }
    };

    Map_Validation_Result legacy = Map_Constraint_Validator.validate(
      tiles,
      data,
      algorithm: Map_Generation_Algorithm.Legacy);
    Map_Validation_Result experimental = Map_Constraint_Validator.validate(
      tiles,
      data,
      algorithm: Map_Generation_Algorithm.Experimental_Constraint);
    Map_Validation_Result default_result = Map_Constraint_Validator.validate(tiles, data);

    Assert.IsTrue(legacy.Is_Valid);
    Assert.IsFalse(experimental.Is_Valid);
    Assert.IsFalse(default_result.Is_Valid);
  }

  [TestMethod]
  public void ValidatesPositiveAndNegativeTerrainGroups()
  {
    Tileset_Generation_Data data = create_data();
    Data_Tileset metadata = new Data_Tileset()
    {
      Terrain_Tags = new List<int>() { 0, 26, 57 }
    };
    int[,] tiles = new int[2, 1]
    {
      { 1 },
      { 2 }
    };
    int[,] terrain = new int[2, 1]
    {
      { 100 },
      { -200 }
    };
    Dictionary<int, int[]> groups = new Dictionary<int, int[]>()
    {
      { 100, new int[] { 26, 57 } },
      { 200, new int[] { 1, 26 } }
    };

    Map_Validation_Result valid = Map_Constraint_Validator.validate(
      tiles,
      data,
      metadata,
      terrain,
      terrain_groups: groups);
    Assert.IsTrue(valid.Is_Valid);

    groups[200] = new int[] { 57 };
    Map_Validation_Result invalid = Map_Constraint_Validator.validate(
      tiles,
      data,
      metadata,
      terrain,
      terrain_groups: groups);
    Assert.IsFalse(invalid.Is_Valid);
    Assert.IsTrue(invalid.Errors.Any(error => error.Contains("violates constraint -200")));
  }

  private static Tileset_Generation_Data create_data()
  {
    Tileset_Generation_Data data = new Tileset_Generation_Data(
      0,
      new Tile_Matching_Data(new HashSet<Tile_Directions>()));
    data.generation_data[1] = new Tile_Data();
    data.generation_data[2] = new Tile_Data();
    data.generation_data[1].Valid_Tile_Priority[(byte) 6][(short) 2] = 1;
    data.generation_data[2].Valid_Tile_Priority[(byte) 4][(short) 1] = 1;
    return data;
  }
}

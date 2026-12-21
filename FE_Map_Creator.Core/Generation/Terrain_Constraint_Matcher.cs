using FEXNA_Library;
using System;
using System.Collections.Generic;

#nullable disable
namespace FE_Map_Creator.Generation;

internal static class Terrain_Constraint_Matcher
{
  internal static bool matches(
    Data_Tileset terrain_tileset,
    int tile,
    int constraint,
    IReadOnlyDictionary<int, int[]> terrain_groups = null)
  {
    if (constraint == 0)
      return true;
    if (terrain_tileset == null || tile < 0 || tile >= terrain_tileset.Terrain_Tags.Count)
      return false;
    int tag = terrain_tileset.Terrain_Tags[tile];
    if (terrain_groups != null && constraint != int.MinValue
      && terrain_groups.TryGetValue(Math.Abs(constraint), out int[] group)
      && group != null)
    {
      bool in_group = Array.IndexOf(group, tag) >= 0;
      return constraint > 0 ? in_group : !in_group;
    }
    return constraint > 0 ? tag == constraint : tag != -constraint;
  }
}

using FEXNA_Library;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

#nullable disable
namespace FE_Map_Creator.Generation;

/// <summary>
/// Data-driven visual rule analyzer and post-solve terrain/lock-preserving refiner derived
/// strictly from <see cref="Tileset_Generation_Data"/> and <see cref="Data_Tileset"/>.
///
/// When <see cref="Map_Generation_Options.Enable_Visual_Rule_Refinement"/> or
/// <see cref="Map_Repair_Options.Enable_Visual_Rule_Refinement"/> is enabled, this helper:
/// 1. Identifies destructible/void terrain tags (weak walls, snags, untagged void) so open
///    generation avoids unscripted breakable hazards unless explicitly constrained.
/// 2. Classifies directional border, shadow, and foliage-halo metatiles from learned corpus
///    terrain distributions so they require real emitter/caster backing and never float
///    along map borders or open floors/roads/meadows.
/// 3. Detects narrow-affinity multi-tile stamp fragments so partial 2x2 clearings and dirt
///    arcs are not torn apart by weak single-occurrence corpus edges.
/// 4. Applies a deterministic, strictly improving post-solve refinement pass across unlocked
///    cells that preserves all locks, terrain constraints, and valid learned adjacencies.
/// </summary>
internal sealed class Visual_Rule_Refiner
{
  private static readonly byte[] Directions = new byte[] { 2, 4, 6, 8 };

  private static readonly HashSet<int> Flat_Ground_Tags = new HashSet<int>()
  {
    1,  // Plains
    2,  // Road
    14, // Sand
    15, // Desert
    23, // Floor
    62, // Deck
  };

  private static readonly HashSet<int> Destructible_Or_Void_Tags = new HashSet<int>()
  {
    0,  // --
    27, // Wall (Weak / Damaged)
    51, // Snag
  };

  private static readonly HashSet<int> Structural_Caster_Tags = new HashSet<int>()
  {
    25, // Fence / House wall
    26, // Wall
    29, // Pillar
    30, // Door
    31, // Throne
    34, // Roof
    35, // Gate
    61, // Gunnel
    63, // Brace
    64, // Mast
    65, // Crenel
  };

  private static readonly HashSet<int> Non_Caster_Prop_Tags = new HashSet<int>()
  {
    32, // Chest
    33, // Chest
    45, // Stairs
    46, // -- (roof/eave transition)
  };

  private static readonly HashSet<int> Foliage_Emitter_Tags = new HashSet<int>()
  {
    1,  // Plains
    12, // Forest
    13, // Thicket
  };

  private readonly Tileset_Generation_Data _generation_data;
  private readonly Data_Tileset _terrain_tileset;
  private readonly short[] _canonical_tiles;
  private readonly Dictionary<short, int> _index_by_canonical;
  private readonly short[][] _aliases_by_index;
  private readonly int[] _primary_terrain_by_index;
  private readonly int[] _total_corpus_weight;
  private readonly int[] _max_dir_weight;
  private readonly int[] _min_dir_weight;
  private readonly int[][] _dir_weights;
  private readonly bool[][] _forbid_map_boundary;
  private readonly HashSet<int>[][] _required_emitter_tags;
  private readonly bool[][] _is_foliage_halo_dir;
  private readonly bool[] _is_narrow_stamp_fragment;
  private readonly int _max_corpus_weight_overall;
  private readonly Dictionary<int, int> _max_corpus_weight_by_terrain;

  internal Visual_Rule_Refiner(
    Tileset_Generation_Data generation_data,
    Data_Tileset terrain_tileset)
  {
    this._generation_data = generation_data ?? throw new ArgumentNullException(nameof(generation_data));
    this._terrain_tileset = terrain_tileset;

    this._canonical_tiles = generation_data.generation_data.Keys
      .Select(key => this.canonicalize((short) key))
      .Distinct()
      .OrderBy(key => key)
      .ToArray();

    int count = this._canonical_tiles.Length;
    this._index_by_canonical = new Dictionary<short, int>(count);
    for (int i = 0; i < count; ++i)
      this._index_by_canonical[this._canonical_tiles[i]] = i;

    this._aliases_by_index = new short[count][];
    this._primary_terrain_by_index = new int[count];
    this._total_corpus_weight = new int[count];
    this._max_dir_weight = new int[count];
    this._min_dir_weight = new int[count];
    this._dir_weights = new int[count][];
    this._forbid_map_boundary = new bool[count][];
    this._required_emitter_tags = new HashSet<int>[count][];
    this._is_foliage_halo_dir = new bool[count][];
    this._is_narrow_stamp_fragment = new bool[count];
    this._max_corpus_weight_by_terrain = new Dictionary<int, int>();

    for (int i = 0; i < count; ++i)
    {
      short canonical = this._canonical_tiles[i];
      short[] aliases = generation_data.identical_tiles
        .Where(pair => pair.Value == canonical)
        .Select(pair => pair.Key)
        .Append(canonical)
        .Distinct()
        .OrderBy(tile => tile)
        .ToArray();
      this._aliases_by_index[i] = aliases;
      this._primary_terrain_by_index[i] = this.resolve_primary_terrain(aliases);
      this._dir_weights[i] = new int[4];
      this._forbid_map_boundary[i] = new bool[4];
      this._required_emitter_tags[i] = new HashSet<int>[4];
      this._is_foliage_halo_dir[i] = new bool[4];
    }

    for (int i = 0; i < count; ++i)
    {
      short canonical = this._canonical_tiles[i];
      Tile_Data data = generation_data.generation_data[canonical];
      int total = 0;
      int max_d = 0;
      int min_d = int.MaxValue;
      for (int slot = 0; slot < Directions.Length; ++slot)
      {
        byte dir = Directions[slot];
        int dw = data.Valid_Tile_Priority.TryGetValue(dir, out Dictionary<short, short> neighbors)
          ? neighbors.Values.Sum(v => (int) v)
          : 0;
        this._dir_weights[i][slot] = dw;
        total += dw;
        if (dw > max_d)
          max_d = dw;
        if (dw < min_d)
          min_d = dw;
      }
      this._total_corpus_weight[i] = total;
      this._max_dir_weight[i] = max_d;
      this._min_dir_weight[i] = min_d == int.MaxValue ? 0 : min_d;

      int tag = this._primary_terrain_by_index[i];
      if (total > this._max_corpus_weight_overall)
        this._max_corpus_weight_overall = total;
      if (!this._max_corpus_weight_by_terrain.TryGetValue(tag, out int cur_max) || total > cur_max)
        this._max_corpus_weight_by_terrain[tag] = total;
    }

    for (int i = 0; i < count; ++i)
      this.analyze_tile_rules(i);
  }

  private void analyze_tile_rules(int index)
  {
    short canonical = this._canonical_tiles[index];
    Tile_Data data = this._generation_data.generation_data[canonical];
    int self_tag = this._primary_terrain_by_index[index];
    bool is_flat_ground = self_tag >= 0 && Flat_Ground_Tags.Contains(self_tag);
    int max_dw = Math.Max(1, this._max_dir_weight[index]);
    int terrain_max_total = this._max_corpus_weight_by_terrain.TryGetValue(self_tag, out int tmax)
      ? Math.Max(1, tmax)
      : Math.Max(1, this._max_corpus_weight_overall);

    bool has_narrow_side = false;
    for (int slot = 0; slot < Directions.Length; ++slot)
    {
      byte dir = Directions[slot];
      int dw = this._dir_weights[index][slot];
      if (dw == 0)
      {
        this._forbid_map_boundary[index][slot] = true;
        continue;
      }

      if (is_flat_ground && dw * 4 < max_dw && this._total_corpus_weight[index] * 5 < terrain_max_total)
      {
        this._forbid_map_boundary[index][slot] = true;
        has_narrow_side = true;
      }

      if (this._terrain_tileset == null || !is_flat_ground)
        continue;

      Dictionary<int, int> weight_by_tag = new Dictionary<int, int>();
      foreach (KeyValuePair<short, short> pair in data.Valid_Tile_Priority[dir])
      {
        int ntag = this.tile_terrain(pair.Key);
        if (ntag < 0)
          continue;
        weight_by_tag[ntag] = weight_by_tag.TryGetValue(ntag, out int prev) ? prev + pair.Value : pair.Value;
      }

      int self_weight = weight_by_tag.TryGetValue(self_tag, out int sw) ? sw : 0;
      double self_share = self_weight / (double) dw;
      if (self_share > 0.42)
        continue;

      // Directional border / shadow / halo metatile on side `dir`:
      this._forbid_map_boundary[index][slot] = true;

      int caster_weight = weight_by_tag
        .Where(kv => Structural_Caster_Tags.Contains(kv.Key))
        .Sum(kv => kv.Value);
      int foliage_weight = weight_by_tag
        .Where(kv => Foliage_Emitter_Tags.Contains(kv.Key))
        .Sum(kv => kv.Value);
      double caster_share = caster_weight / (double) dw;
      double foliage_share = foliage_weight / (double) dw;

      HashSet<int> emitters = new HashSet<int>();
      if (self_tag == 2 && foliage_share >= 0.18 && caster_share < 0.55)
      {
        // Road grass/foliage halo border (e.g. village road-to-lawn fringes).
        foreach (int ftag in Foliage_Emitter_Tags)
          emitters.Add(ftag);
        this._is_foliage_halo_dir[index][slot] = true;
      }
      else if (caster_share >= 0.48 && foliage_share < 0.15)
      {
        // Structural wall/fence/pillar/roof shadow tile: flat props (stairs/chests) cannot cast it.
        foreach (int ctag in Structural_Caster_Tags)
          emitters.Add(ctag);
      }
      else
      {
        foreach (KeyValuePair<int, int> kv in weight_by_tag)
        {
          if (kv.Key == self_tag || Non_Caster_Prop_Tags.Contains(kv.Key) || Destructible_Or_Void_Tags.Contains(kv.Key))
            continue;
          if (kv.Value / (double) dw >= 0.12)
            emitters.Add(kv.Key);
        }
      }

      if (emitters.Count > 0)
        this._required_emitter_tags[index][slot] = emitters;
    }

    // Detect multi-tile stamp corners / clearing quarters / rare transition blemishes on flat ground:
    if (is_flat_ground && this._total_corpus_weight[index] * 6 < terrain_max_total)
    {
      bool strong_single_partner = false;
      for (int slot = 0; slot < Directions.Length; ++slot)
      {
        byte dir = Directions[slot];
        int dw = this._dir_weights[index][slot];
        if (dw <= 0)
          continue;
        int max_nb = data.Valid_Tile_Priority[dir].Values.Count > 0
          ? data.Valid_Tile_Priority[dir].Values.Max(v => (int) v)
          : 0;
        if (max_nb / (double) dw >= 0.35)
        {
          strong_single_partner = true;
          break;
        }
      }
      if (has_narrow_side || strong_single_partner || this._total_corpus_weight[index] * 12 < terrain_max_total)
        this._is_narrow_stamp_fragment[index] = true;
    }
  }

  internal bool is_unrequested_destructible_candidate(
    short[] aliases,
    int terrain_constraint,
    IReadOnlyDictionary<int, int[]> terrain_groups)
  {
    if (this._terrain_tileset == null || aliases == null || aliases.Length == 0)
      return false;
    if (explicitly_requests_destructible(terrain_constraint, terrain_groups))
      return false;

    bool any_non_destructible = false;
    foreach (short alias in aliases)
    {
      if (terrain_constraint != 0
        && !Terrain_Constraint_Matcher.matches(this._terrain_tileset, alias, terrain_constraint, terrain_groups))
        continue;
      int tag = this.tile_terrain(alias);
      if (tag < 0 || !Destructible_Or_Void_Tags.Contains(tag))
      {
        any_non_destructible = true;
        break;
      }
    }
    return !any_non_destructible;
  }

  internal bool forbids_off_map_boundary(short canonical, byte direction)
  {
    if (!this._index_by_canonical.TryGetValue(this.canonicalize(canonical), out int idx))
      return false;
    return this._forbid_map_boundary[idx][direction_slot(direction)];
  }

  internal int corpus_weight(short canonical)
  {
    return this._index_by_canonical.TryGetValue(this.canonicalize(canonical), out int idx)
      ? Math.Max(1, this._total_corpus_weight[idx])
      : 1;
  }

  internal double in_search_harmony_multiplier(
    short canonical,
    Cell cell,
    Map_State state,
    Func<int, int, short?> assigned_canonical_at)
  {
    if (!this._index_by_canonical.TryGetValue(this.canonicalize(canonical), out int idx))
      return 1.0;

    double multiplier = 1.0;
    // Scale prior gently by corpus representation so rare transition/blemish tiles are not
    // treated identically to common open base tiles.
    int tag = this._primary_terrain_by_index[idx];
    int tmax = this._max_corpus_weight_by_terrain.TryGetValue(tag, out int m) ? Math.Max(1, m) : 1;
    double freq_ratio = Math.Max(0.02, this._total_corpus_weight[idx] / (double) tmax);
    multiplier *= 0.35 + 0.65 * Math.Sqrt(freq_ratio);
    if (this._is_narrow_stamp_fragment[idx])
      multiplier *= 0.30;

    for (int slot = 0; slot < Directions.Length; ++slot)
    {
      byte dir = Directions[slot];
      Cell nb = neighbor_cell(cell, dir);
      if (state.is_off_map(nb.X, nb.Y))
      {
        if (this._forbid_map_boundary[idx][slot])
          multiplier *= 0.002;
        continue;
      }

      short? nb_canonical = assigned_canonical_at(nb.X, nb.Y);
      if (!nb_canonical.HasValue)
      {
        int constrained_terrain = state.Terrain[nb.X, nb.Y];
        HashSet<int> req_emitters = this._required_emitter_tags[idx][slot];
        if (req_emitters != null && constrained_terrain > 0 && !req_emitters.Contains(constrained_terrain))
          multiplier *= 0.01;
        continue;
      }

      int fwd = this.edge_weight(this._canonical_tiles[idx], dir, nb_canonical.Value);
      int rev = this.edge_weight(nb_canonical.Value, (byte) (10 - dir), this._canonical_tiles[idx]);
      if (fwd >= 2 && rev >= 2)
        multiplier *= 1.35;
      else if (fwd <= 1 || rev <= 1)
        multiplier *= 0.35;

      if (this._terrain_tileset != null
        && this._index_by_canonical.TryGetValue(this.canonicalize(nb_canonical.Value), out int nb_idx))
      {
        int nb_tag = this._primary_terrain_by_index[nb_idx];
        HashSet<int> emitters = this._required_emitter_tags[idx][slot];
        if (emitters != null)
        {
          if (emitters.Contains(nb_tag))
            multiplier *= 1.8;
          else
            multiplier *= 0.004;
        }
        else if (tag == 2 && Foliage_Emitter_Tags.Contains(nb_tag))
        {
          // Prefer matching road grass-halo tile when bordering grass/forest.
          multiplier *= 0.25;
        }

        // Reciprocal check: if the already-placed neighbor requires an emitter toward us, check us!
        int opp_slot = direction_slot((byte) (10 - dir));
        HashSet<int> nb_emitters = this._required_emitter_tags[nb_idx][opp_slot];
        if (nb_emitters != null && !nb_emitters.Contains(tag))
          multiplier *= 0.01;
      }
    }

    return Math.Max(1e-6, multiplier);
  }

  /// <summary>
  /// Runs a deterministic, strictly-improving post-solve refinement pass over unlocked
  /// drawn cells. Preserves all locked cells, undrawn holes, terrain constraints, and
  /// valid learned adjacencies.
  /// </summary>
  internal void refine(
    Map_State state,
    Map_Generation_Algorithm algorithm,
    int seed,
    Tile_Drawn_Callback tile_drawn = null,
    CancellationToken cancellation_token = default)
  {
    if (state == null || this._canonical_tiles.Length == 0)
      return;

    bool require_bidirectional = algorithm == Map_Generation_Algorithm.Experimental_Constraint;
    const int Max_Passes = 5;
    for (int pass = 0; pass < Max_Passes; ++pass)
    {
      cancellation_token.ThrowIfCancellationRequested();
      bool changed_any = false;
      for (int y = 0; y < state.Height; ++y)
      {
        for (int x = 0; x < state.Width; ++x)
        {
          cancellation_token.ThrowIfCancellationRequested();
          if (state.Locked[x, y] || !state.Drawn[x, y] || state.Tiles[x, y] <= 0)
            continue;

          int current_tile = state.Tiles[x, y];
          short current_canonical = this.canonicalize((short) current_tile);
          if (!this._index_by_canonical.TryGetValue(current_canonical, out int current_idx))
            continue;

          int current_tag = this.tile_terrain(current_tile);
          int constraint = state.Terrain[x, y];
          bool current_is_unrequested_destructible =
            current_tag >= 0
            && Destructible_Or_Void_Tags.Contains(current_tag)
            && !explicitly_requests_destructible(constraint, state.Terrain_Groups);

          double current_score = this.evaluate_cell_score(state, x, y, current_idx, current_tag, constraint);
          // Skip cells that already have clean directional backing, non-destructible terrain,
          // and no stamp/edge defects.
          if (!current_is_unrequested_destructible && !this.cell_has_visual_defect(state, x, y, current_idx))
            continue;

          int best_idx = -1;
          short best_alias = 0;
          double best_score = current_score + 20.0;

          for (int cand_idx = 0; cand_idx < this._canonical_tiles.Length; ++cand_idx)
          {
            if (!this.try_pick_compatible_alias(
              cand_idx,
              current_tag,
              current_is_unrequested_destructible,
              constraint,
              state.Terrain_Groups,
              seed,
              x,
              y,
              pass,
              out short alias,
              out int alias_tag))
            {
              continue;
            }

            if (!this.is_valid_with_drawn_neighbors(state, x, y, this._canonical_tiles[cand_idx], require_bidirectional))
              continue;

            double score = this.evaluate_cell_score(state, x, y, cand_idx, alias_tag, constraint);
            if (score > best_score
              || Math.Abs(score - best_score) <= 1e-9 && best_idx >= 0 && alias < best_alias)
            {
              best_score = score;
              best_idx = cand_idx;
              best_alias = alias;
            }
          }

          if (best_idx >= 0 && best_alias != current_tile)
          {
            state.Tiles[x, y] = best_alias;
            tile_drawn?.Invoke(x, y, best_alias);
            changed_any = true;
          }
        }
      }
      if (this.try_heal_coupled_defect_chains(state, require_bidirectional, seed, pass, tile_drawn))
        changed_any = true;
      if (!changed_any)
        break;
    }
  }

  /// <summary>
  /// Heals 2-to-4-cell orthogonal chains of unbacked directional border/shadow tiles that
  /// lock one another against single-cell replacement (for example, a vertical column of
  /// west-shadow floor/road tiles along x=0 where each tile only connects vertically to
  /// another west-shadow tile).
  /// </summary>
  private bool try_heal_coupled_defect_chains(
    Map_State state,
    bool require_bidirectional,
    int seed,
    int pass,
    Tile_Drawn_Callback tile_drawn)
  {
    bool changed = false;
    bool[,] visited = new bool[state.Width, state.Height];
    for (int y = 0; y < state.Height; ++y)
    {
      for (int x = 0; x < state.Width; ++x)
      {
        if (visited[x, y] || state.Locked[x, y] || !state.Drawn[x, y] || state.Tiles[x, y] <= 0)
          continue;
        short c0 = this.canonicalize((short) state.Tiles[x, y]);
        if (!this._index_by_canonical.TryGetValue(c0, out int idx0)
          || !this.cell_has_visual_defect(state, x, y, idx0))
        {
          continue;
        }

        int tag = this.tile_terrain(state.Tiles[x, y]);
        if (tag < 0 || !Flat_Ground_Tags.Contains(tag))
          continue;

        // Collect up to 6 connected unlocked same-terrain defect cells:
        List<Cell> cluster = new List<Cell>();
        Queue<Cell> queue = new Queue<Cell>();
        queue.Enqueue(new Cell(x, y));
        visited[x, y] = true;
        while (queue.Count > 0 && cluster.Count < 6)
        {
          Cell cur = queue.Dequeue();
          cluster.Add(cur);
          foreach (byte dir in Directions)
          {
            Cell nb = neighbor_cell(cur, dir);
            if (state.is_off_map(nb.X, nb.Y)
              || visited[nb.X, nb.Y]
              || state.Locked[nb.X, nb.Y]
              || !state.Drawn[nb.X, nb.Y]
              || state.Tiles[nb.X, nb.Y] <= 0
              || this.tile_terrain(state.Tiles[nb.X, nb.Y]) != tag)
            {
              continue;
            }
            short nbc = this.canonicalize((short) state.Tiles[nb.X, nb.Y]);
            if (!this._index_by_canonical.TryGetValue(nbc, out int nb_idx)
              || !this.cell_has_visual_defect(state, nb.X, nb.Y, nb_idx))
            {
              continue;
            }
            visited[nb.X, nb.Y] = true;
            queue.Enqueue(nb);
          }
        }

        if (cluster.Count < 2)
          continue;

        // Find highest-corpus-weight self-looping open base candidate of `tag` that satisfies all
        // external neighbors and every cell's terrain constraint:
        HashSet<(int, int)> cluster_set = new HashSet<(int, int)>(cluster.Select(c => (c.X, c.Y)));
        double before_sum = 0.0;
        foreach (Cell c in cluster)
        {
          int c_idx = this._index_by_canonical[this.canonicalize((short) state.Tiles[c.X, c.Y])];
          before_sum += this.evaluate_cell_score(state, c.X, c.Y, c_idx, tag, state.Terrain[c.X, c.Y]);
        }

        int best_cand = -1;
        short[] best_aliases = null;
        double best_sum = before_sum + 25.0 * cluster.Count;

        for (int cand_idx = 0; cand_idx < this._canonical_tiles.Length; ++cand_idx)
        {
          short cand_c = this._canonical_tiles[cand_idx];
          // Must connect to itself along every internal edge in the cluster:
          bool internal_ok = true;
          foreach (Cell c in cluster)
          {
            foreach (byte dir in Directions)
            {
              Cell nb = neighbor_cell(c, dir);
              if (!cluster_set.Contains((nb.X, nb.Y)))
                continue;
              if (this.edge_weight(cand_c, dir, cand_c) <= 0)
              {
                internal_ok = false;
                break;
              }
            }
            if (!internal_ok)
              break;
          }
          if (!internal_ok)
            continue;

          short[] aliases = new short[cluster.Count];
          bool all_cells_ok = true;
          for (int k = 0; k < cluster.Count; ++k)
          {
            Cell c = cluster[k];
            if (!this.try_pick_compatible_alias(
              cand_idx,
              tag,
              false,
              state.Terrain[c.X, c.Y],
              state.Terrain_Groups,
              seed,
              c.X,
              c.Y,
              pass,
              out short alias,
              out _))
            {
              all_cells_ok = false;
              break;
            }
            foreach (byte dir in Directions)
            {
              Cell nb = neighbor_cell(c, dir);
              if (cluster_set.Contains((nb.X, nb.Y))
                || state.is_off_map(nb.X, nb.Y)
                || !state.Drawn[nb.X, nb.Y]
                || state.Tiles[nb.X, nb.Y] <= 0)
              {
                continue;
              }
              short nb_c = this.canonicalize((short) state.Tiles[nb.X, nb.Y]);
              bool fwd = this.edge_weight(cand_c, dir, nb_c) > 0;
              bool rev = this.edge_weight(nb_c, (byte) (10 - dir), cand_c) > 0;
              if (require_bidirectional ? !(fwd && rev) : !(fwd || rev))
              {
                all_cells_ok = false;
                break;
              }
            }
            if (!all_cells_ok)
              break;
            aliases[k] = alias;
          }
          if (!all_cells_ok)
            continue;

          int[] saved = cluster.Select(c => state.Tiles[c.X, c.Y]).ToArray();
          for (int k = 0; k < cluster.Count; ++k)
            state.Tiles[cluster[k].X, cluster[k].Y] = aliases[k];
          double after_sum = 0.0;
          foreach (Cell c in cluster)
            after_sum += this.evaluate_cell_score(state, c.X, c.Y, cand_idx, tag, state.Terrain[c.X, c.Y]);
          for (int k = 0; k < cluster.Count; ++k)
            state.Tiles[cluster[k].X, cluster[k].Y] = saved[k];

          if (after_sum > best_sum)
          {
            best_sum = after_sum;
            best_cand = cand_idx;
            best_aliases = aliases;
          }
        }

        if (best_cand >= 0)
        {
          for (int k = 0; k < cluster.Count; ++k)
          {
            Cell c = cluster[k];
            if (state.Tiles[c.X, c.Y] != best_aliases[k])
            {
              state.Tiles[c.X, c.Y] = best_aliases[k];
              tile_drawn?.Invoke(c.X, c.Y, best_aliases[k]);
              changed = true;
            }
          }
        }
      }
    }
    return changed;
  }

  private bool cell_has_visual_defect(Map_State state, int x, int y, int idx)
  {
    if (this._is_narrow_stamp_fragment[idx])
    {
      // Check if its narrow/partner side has a strong partner connection; if not, it's a torn stamp.
      for (int slot = 0; slot < Directions.Length; ++slot)
      {
        byte dir = Directions[slot];
        Cell nb = neighbor_cell(new Cell(x, y), dir);
        if (state.is_off_map(nb.X, nb.Y))
          return true;
        if (!state.Drawn[nb.X, nb.Y] || state.Tiles[nb.X, nb.Y] <= 0)
          continue;
        short nb_c = this.canonicalize((short) state.Tiles[nb.X, nb.Y]);
        int fwd = this.edge_weight(this._canonical_tiles[idx], dir, nb_c);
        int dw = Math.Max(1, this._dir_weights[idx][slot]);
        if (fwd <= 3 || (dw * 4 < this._max_dir_weight[idx] && fwd * 3 < dw))
          return true;
      }
      if (this._total_corpus_weight[idx] * 12 < this.max_weight_for_index(idx))
        return true;
    }

    int self_tag = this._primary_terrain_by_index[idx];
    for (int slot = 0; slot < Directions.Length; ++slot)
    {
      byte dir = Directions[slot];
      Cell nb = neighbor_cell(new Cell(x, y), dir);
      if (state.is_off_map(nb.X, nb.Y))
      {
        if (this._forbid_map_boundary[idx][slot])
          return true;
        continue;
      }
      if (!state.Drawn[nb.X, nb.Y] || state.Tiles[nb.X, nb.Y] <= 0)
        continue;

      int nb_tile = state.Tiles[nb.X, nb.Y];
      short nb_c = this.canonicalize((short) nb_tile);
      int fwd = this.edge_weight(this._canonical_tiles[idx], dir, nb_c);
      int rev = this.edge_weight(nb_c, (byte) (10 - dir), this._canonical_tiles[idx]);
      if (fwd <= 1 || rev <= 1)
        return true;

      if (this._terrain_tileset != null)
      {
        int nb_tag = this.tile_terrain(nb_tile);
        HashSet<int> emitters = this._required_emitter_tags[idx][slot];
        if (emitters != null && !emitters.Contains(nb_tag))
          return true;
        if (self_tag == 2 && Foliage_Emitter_Tags.Contains(nb_tag) && !this._is_foliage_halo_dir[idx][slot])
          return true;
      }
    }

    return false;
  }

  private double evaluate_cell_score(
    Map_State state,
    int x,
    int y,
    int idx,
    int tile_tag,
    int terrain_constraint)
  {
    double score = 0.0;
    if (tile_tag < 0 || !Destructible_Or_Void_Tags.Contains(tile_tag)
      || explicitly_requests_destructible(terrain_constraint, state.Terrain_Groups))
    {
      score += 1000.0;
    }

    int tmax = this.max_weight_for_index(idx);
    double freq_ratio = Math.Max(0.01, this._total_corpus_weight[idx] / (double) tmax);
    score += 35.0 * Math.Sqrt(freq_ratio);

    if (!this._is_narrow_stamp_fragment[idx])
      score += 140.0;

    int same_neighbors = 0;
    long mutual_weight_sum = 0;
    for (int slot = 0; slot < Directions.Length; ++slot)
    {
      byte dir = Directions[slot];
      Cell nb = neighbor_cell(new Cell(x, y), dir);
      if (state.is_off_map(nb.X, nb.Y))
      {
        if (!this._forbid_map_boundary[idx][slot])
          score += 420.0;
        continue;
      }
      if (!state.Drawn[nb.X, nb.Y] || state.Tiles[nb.X, nb.Y] <= 0)
      {
        score += 200.0;
        continue;
      }

      int nb_tile = state.Tiles[nb.X, nb.Y];
      short nb_c = this.canonicalize((short) nb_tile);
      if (nb_c == this._canonical_tiles[idx])
        ++same_neighbors;

      int fwd = this.edge_weight(this._canonical_tiles[idx], dir, nb_c);
      int rev = this.edge_weight(nb_c, (byte) (10 - dir), this._canonical_tiles[idx]);
      mutual_weight_sum += fwd + rev;
      if (fwd >= 2 && rev >= 2)
        score += 110.0;
      else if (fwd >= 1 && rev >= 1)
        score += 30.0;

      if (this._terrain_tileset != null)
      {
        int nb_tag = this.tile_terrain(nb_tile);
        HashSet<int> emitters = this._required_emitter_tags[idx][slot];
        if (emitters != null)
        {
          if (emitters.Contains(nb_tag))
            score += 420.0;
          else
            score -= 250.0;
        }
        else
        {
          score += 400.0;
          if (tile_tag == 2 && Foliage_Emitter_Tags.Contains(nb_tag))
          {
            // Open road touching grass/forest prefers a directional grass-halo road tile.
            score -= 190.0;
          }
        }
      }
      else
      {
        score += 400.0;
      }
    }

    // 2x2 quadrant cycle closure bonus (checks all 4 diagonal corners around (x, y)):
    score += 45.0 * this.count_closed_quads(state, x, y, this._canonical_tiles[idx]);
    score += Math.Min(35.0, 4.0 * Math.Log(1.0 + mutual_weight_sum));
    score -= same_neighbors * 6.0;
    return score;
  }

  private int count_closed_quads(Map_State state, int x, int y, short canonical)
  {
    int closed = 0;
    // (horiz_dx, horiz_dir, vert_dy, vert_dir)
    (int dx, byte hdir, int dy, byte vdir)[] quads = new (int, byte, int, byte)[]
    {
      (-1, 4, -1, 8),
      ( 1, 6, -1, 8),
      (-1, 4,  1, 2),
      ( 1, 6,  1, 2),
    };
    foreach ((int dx, byte hdir, int dy, byte vdir) in quads)
    {
      if (state.is_off_map(x + dx, y + dy)
        || !state.Drawn[x + dx, y]
        || !state.Drawn[x, y + dy]
        || !state.Drawn[x + dx, y + dy]
        || state.Tiles[x + dx, y] <= 0
        || state.Tiles[x, y + dy] <= 0
        || state.Tiles[x + dx, y + dy] <= 0)
      {
        continue;
      }
      short ch = this.canonicalize((short) state.Tiles[x + dx, y]);
      short cv = this.canonicalize((short) state.Tiles[x, y + dy]);
      short cd = this.canonicalize((short) state.Tiles[x + dx, y + dy]);
      if (this.edge_weight(canonical, hdir, ch) > 0
        && this.edge_weight(canonical, vdir, cv) > 0
        && this.edge_weight(ch, vdir, cd) > 0
        && this.edge_weight(cv, hdir, cd) > 0)
      {
        ++closed;
      }
    }
    return closed;
  }

  private bool is_valid_with_drawn_neighbors(
    Map_State state,
    int x,
    int y,
    short canonical,
    bool require_bidirectional)
  {
    foreach (byte dir in Directions)
    {
      Cell nb = neighbor_cell(new Cell(x, y), dir);
      if (state.is_off_map(nb.X, nb.Y) || !state.Drawn[nb.X, nb.Y] || state.Tiles[nb.X, nb.Y] <= 0)
        continue;
      short nb_c = this.canonicalize((short) state.Tiles[nb.X, nb.Y]);
      bool fwd = this.edge_weight(canonical, dir, nb_c) > 0;
      bool rev = this.edge_weight(nb_c, (byte) (10 - dir), canonical) > 0;
      if (require_bidirectional ? !(fwd && rev) : !(fwd || rev))
        return false;
    }
    return true;
  }

  private bool try_pick_compatible_alias(
    int cand_idx,
    int current_tag,
    bool healing_destructible,
    int terrain_constraint,
    IReadOnlyDictionary<int, int[]> terrain_groups,
    int seed,
    int x,
    int y,
    int pass,
    out short chosen_alias,
    out int chosen_tag)
  {
    chosen_alias = 0;
    chosen_tag = -1;
    short[] aliases = this._aliases_by_index[cand_idx];
    List<short> valid = new List<short>(aliases.Length);
    foreach (short alias in aliases)
    {
      if (alias <= 0)
        continue;
      if (this._terrain_tileset != null)
      {
        if (terrain_constraint != 0
          && !Terrain_Constraint_Matcher.matches(this._terrain_tileset, alias, terrain_constraint, terrain_groups))
          continue;
        int atag = this.tile_terrain(alias);
        if (healing_destructible)
        {
          // Replace weak wall (27) with intact wall (26), or snag/void with safe solid/open terrain.
          if (Destructible_Or_Void_Tags.Contains(atag))
            continue;
          if (current_tag == 27 && atag != 26 && terrain_constraint == 0)
            continue;
        }
        else if (current_tag >= 0 && atag != current_tag)
        {
          // Strictly preserve gameplay terrain tag on all normal cells!
          continue;
        }
      }
      valid.Add(alias);
    }
    if (valid.Count == 0)
      return false;

    int pick = valid.Count == 1
      ? 0
      : Math.Abs(mix_hash(seed, x, y, pass, cand_idx)) % valid.Count;
    chosen_alias = valid[pick];
    chosen_tag = this.tile_terrain(chosen_alias);
    return true;
  }

  private int edge_weight(short source_canonical, byte direction, short target_canonical)
  {
    if (!this._generation_data.generation_data.TryGetValue(source_canonical, out Tile_Data data)
      || data == null
      || !data.Valid_Tile_Priority.TryGetValue(direction, out Dictionary<short, short> neighbors)
      || !neighbors.TryGetValue(target_canonical, out short w))
    {
      return 0;
    }
    return w;
  }

  private int max_weight_for_index(int idx)
  {
    int tag = this._primary_terrain_by_index[idx];
    return this._max_corpus_weight_by_terrain.TryGetValue(tag, out int m)
      ? Math.Max(1, m)
      : Math.Max(1, this._max_corpus_weight_overall);
  }

  private int resolve_primary_terrain(short[] aliases)
  {
    if (this._terrain_tileset == null)
      return -1;
    foreach (short alias in aliases)
    {
      int tag = this.tile_terrain(alias);
      if (tag >= 0)
        return tag;
    }
    return -1;
  }

  private int tile_terrain(int tile)
  {
    if (this._terrain_tileset == null || tile < 0 || tile >= this._terrain_tileset.Terrain_Tags.Count)
      return -1;
    return this._terrain_tileset.Terrain_Tags[tile];
  }

  private short canonicalize(short tile)
  {
    return this._generation_data.identical_tiles.TryGetValue(tile, out short mapped) ? mapped : tile;
  }

  private static bool explicitly_requests_destructible(
    int terrain_constraint,
    IReadOnlyDictionary<int, int[]> terrain_groups)
  {
    if (terrain_constraint <= 0)
      return false;
    if (Destructible_Or_Void_Tags.Contains(terrain_constraint))
      return true;
    if (terrain_groups != null
      && terrain_groups.TryGetValue(terrain_constraint, out int[] group)
      && group != null
      && group.Length > 0
      && group.All(Destructible_Or_Void_Tags.Contains))
    {
      return true;
    }
    return false;
  }

  private static int direction_slot(byte direction)
  {
    return direction switch
    {
      2 => 0,
      4 => 1,
      6 => 2,
      8 => 3,
      _ => throw new ArgumentOutOfRangeException(nameof(direction)),
    };
  }

  private static Cell neighbor_cell(Cell cell, byte direction)
  {
    return direction switch
    {
      2 => new Cell(cell.X, cell.Y + 1),
      4 => new Cell(cell.X - 1, cell.Y),
      6 => new Cell(cell.X + 1, cell.Y),
      8 => new Cell(cell.X, cell.Y - 1),
      _ => throw new ArgumentOutOfRangeException(nameof(direction)),
    };
  }

  private static int mix_hash(int seed, int x, int y, int pass, int cand)
  {
    unchecked
    {
      uint h = (uint) seed;
      h = (h ^ (uint) x) * 0x85EBCA6Bu;
      h = (h ^ (uint) y) * 0xC2B2AE35u;
      h = (h ^ (uint) pass) * 0x27D4EB2Fu;
      h = (h ^ (uint) cand) * 0x165667B1u;
      h ^= h >> 15;
      return (int) (h & 0x7FFFFFFFu);
    }
  }
}

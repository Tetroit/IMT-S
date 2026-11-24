using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using ProceduralGeneration.Baking;
using UnityEditor;
using UnityEngine;

namespace ProceduralGeneration.Editor
{
    /// <summary>
    /// Bakes the tiles of a <see cref="TerrainConfig"/> from its download folder into its baked folder, then rebuilds
    /// the area index. Editor only, it runs on the main thread with a cancelable progress bar.
    /// </summary>
    public static class AreaBakeRunner
    {
        /// <summary>Folders and settings of <paramref name="config"/>'s bake, null with a reason when it cannot bake.</summary>
        public static string Validate(TerrainConfig config)
        {
            if (config == null)
                return "No terrain config.";
            if (config.bakeSettings == null)
                return "The terrain config has no bake settings.";
            if (string.IsNullOrWhiteSpace(config.downloadDstFolder))
                return "The terrain config has no download folder, the tiles are read from it.";
            if (string.IsNullOrWhiteSpace(config.bakedFolder))
                return "The terrain config has no baked folder.";
            return null;
        }

        public static string BakedRoot(TerrainConfig config) => Path.GetFullPath(config.bakedFolder);

        /// <param name="force">Rebuilds every section, not only the stale ones.</param>
        public static void BakeArea(TerrainConfig config, bool force)
        {
            string invalid = Validate(config);
            if (invalid != null)
            {
                Logger.Logger.LogError(invalid, "ProcGen", config);
                return;
            }
            TileBakeSettings settings = config.bakeSettings;
            string rawRoot = Path.GetFullPath(config.downloadDstFolder);
            string bakedRoot = BakedRoot(config);
            if (TileDownloadBatch.ToAssetPath(bakedRoot) != null)
                Logger.Logger.LogWarning($"Baked folder {bakedRoot} is inside Assets, Unity imports every tile file. Move it outside Assets", "ProcGen", config);

            var watch = Stopwatch.StartNew();
            int baked = 0, upToDate = 0, skipped = 0, failed = 0;
            long bytes = 0;
            bool cancelled = false;
            try
            {
                for (int i = 0; i < config.tiles.Count; i++)
                {
                    TileBounds tile = config.tiles[i];
                    string name = TileDownloadBatch.FolderName(tile);
                    if (EditorUtility.DisplayCancelableProgressBar("Bake Area", $"{name} ({i + 1}/{config.tiles.Count})", i / (float)config.tiles.Count))
                    {
                        cancelled = true;
                        break;
                    }

                    string folder = Path.Combine(rawRoot, name);
                    if (!TileSource.TryOpen(folder, out var source, out string error))
                    {
                        Logger.Logger.LogWarning($"Tile {name}: {error}, skipping", "ProcGen", config);
                        skipped++;
                        continue;
                    }

                    try
                    {
                        TileBakeResult result = TileBaker.BakeTile(source, settings, bakedRoot, force);
                        bytes += result.fileBytes;
                        if (result.changed)
                        {
                            baked++;
                            Logger.Logger.Log($"Baked {name}: {Describe(result)}", "ProcGen", config);
                        }
                        else
                        {
                            upToDate++;
                        }
                        foreach (string warning in result.warnings)
                            Logger.Logger.LogWarning($"Tile {name}: {warning}", "ProcGen", config);
                    }
                    catch (Exception e)
                    {
                        // One broken tile never stops the others.
                        Logger.Logger.LogError($"Tile {name} failed: {e}", "ProcGen", config);
                        failed++;
                    }
                    finally
                    {
                        // A tile's decoded images are ~100 MB, they must not pile up between tiles.
                        source = null;
                        GC.Collect();
                    }
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }

            RebuildIndex(config);

            string summary = $"Bake of {config.tiles.Count} tiles into {bakedRoot}: {baked} baked, {upToDate} up to date, " +
                             $"{skipped} skipped (not downloaded), {failed} failed, {bytes / (1024.0 * 1024.0):0.0} MB of tiles, " +
                             $"{watch.Elapsed.TotalSeconds:0.0} s";
            if (cancelled)
                summary += ", cancelled";
            if (skipped > 0 || failed > 0 || cancelled)
                Logger.Logger.LogWarning(summary, "ProcGen", config);
            else
                Logger.Logger.Log(summary, "ProcGen", config);
        }

        /// <summary>Rebuilds area.index and area.json from the tile files in the baked folder.</summary>
        public static void RebuildIndex(TerrainConfig config)
        {
            string invalid = Validate(config);
            if (invalid != null)
            {
                Logger.Logger.LogError(invalid, "ProcGen", config);
                return;
            }
            string bakedRoot = BakedRoot(config);
            var warnings = new List<string>();
            AreaIndex index = AreaIndex.Build(bakedRoot, warnings);
            foreach (string warning in warnings)
                Logger.Logger.LogWarning(warning, "ProcGen", config);
            string path = Path.Combine(bakedRoot, AreaIndex.FileName);
            index.Save(path);
            WriteManifest(Path.Combine(bakedRoot, AreaIndex.ManifestFileName), index, config.bakeSettings);
            Logger.Logger.Log($"Indexed {index.tiles.Count} tiles, {index.palette.Count} terrain classes, " +
                              $"{new FileInfo(path).Length / 1024.0:0} KB: {path}", "ProcGen", config);
        }

        /// <summary>Human readable summary of the bake, for diffs and tools. The runtime does not read it.</summary>
        private static void WriteManifest(string path, AreaIndex index, TileBakeSettings settings)
        {
            var zooms = index.tiles.GroupBy(t => t.key.zoom).OrderBy(g => g.Key)
                .Select(g => $"\"{g.Key}\": {g.Count()}");
            string json = "{\n" +
                          $"  \"tileFormatVersion\": {TileFile.FormatVersion},\n" +
                          $"  \"indexFormatVersion\": {AreaIndex.FormatVersion},\n" +
                          $"  \"bakedUtc\": \"{DateTime.UtcNow:o}\",\n" +
                          $"  \"tileCount\": {index.tiles.Count},\n" +
                          $"  \"tilesPerZoom\": {{ {string.Join(", ", zooms)} }},\n" +
                          $"  \"terrainClasses\": {index.palette.Count},\n" +
                          $"  \"settings\": {JsonUtility.ToJson(settings, true).Replace("\n", "\n  ")}\n" +
                          "}\n";
            File.WriteAllText(path, json);
        }

        private static string Describe(TileBakeResult result)
        {
            var parts = new List<string>();
            if (result.baked.Count > 0)
                parts.Add("rebuilt " + string.Join(", ", result.baked));
            if (result.removed.Count > 0)
                parts.Add("removed " + string.Join(", ", result.removed));
            if (result.houseCount >= 0)
                parts.Add($"{result.houseCount} houses");
            if (result.treeCount >= 0)
                parts.Add($"{result.treeCount} trees");
            if (result.roadEdgeCount >= 0)
                parts.Add($"{result.roadEdgeCount} road edges");
            parts.Add($"{result.fileBytes / 1024.0:0} KB");
            return string.Join(", ", parts);
        }
    }
}

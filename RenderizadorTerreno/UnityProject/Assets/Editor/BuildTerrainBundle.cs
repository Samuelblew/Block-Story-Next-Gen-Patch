using System;
using System.IO;
using UnityEditor;

public static class BuildTerrainBundle
{
    public static void Run()
    {
        const string directory = "BuiltBundles";
        Directory.CreateDirectory(directory);
        var definitions = new[]
        {
            new AssetBundleBuild
            {
                assetBundleName = "blockstory-terrain",
                assetNames = new[]
                {
                    "Assets/OpaqueTerrain.shader", "Assets/Horizon.shader", "Assets/Leaves.shader", "Assets/Grass.shader",
                    "Assets/Glass.shader", "Assets/TerrainBloom.shader", "Assets/WaterSurface.shader",
                    "Assets/Model.shader", "Assets/ModelTransparent.shader", "Assets/Character.shader", "Assets/Sky.shader", "Assets/Clouds.shader", "Assets/GrassBlades.shader",
                    "Assets/MotionVectors.shader", "Assets/PathTrace.compute",
                    "Assets/ScreenLight.compute", "Assets/RtTrace.compute", "Assets/GrassBlades.compute", "Assets/GrassBladesRT.compute"
                }
            }
        };
        var result = BuildPipeline.BuildAssetBundles(directory, definitions,
            BuildAssetBundleOptions.StrictMode | BuildAssetBundleOptions.ChunkBasedCompression,
            BuildTarget.StandaloneWindows64);
        if (result == null || !File.Exists(Path.Combine(directory, "blockstory-terrain")))
            throw new InvalidOperationException("Terrain bundle build failed.");
    }
}





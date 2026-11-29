using System;
using System.IO;
using UnityEditor;

public static class BuildShaderBundle
{
    public static void Run()
    {
        const string directory = "BuiltBundles";
        Directory.CreateDirectory(directory);
        var definitions = new[]
        {
            new AssetBundleBuild
            {
                assetBundleName = "blockstory-shader",
                assetNames = new[]
                {
                    "Assets/ShaderNew/Terrain.shader",
                    "Assets/ShaderNew/Leaves.shader",
                    "Assets/ShaderNew/Grass.shader",
                    "Assets/ShaderNew/Water.shader",
                    "Assets/ShaderNew/Glass.shader",
                    "Assets/ShaderNew/Model.shader",
                    "Assets/ShaderNew/ModelTransparent.shader"
                }
            }
        };
        var result = BuildPipeline.BuildAssetBundles(directory, definitions,
            BuildAssetBundleOptions.StrictMode | BuildAssetBundleOptions.ChunkBasedCompression,
            BuildTarget.StandaloneWindows64);
        if (result == null || !File.Exists(Path.Combine(directory, "blockstory-shader")))
            throw new InvalidOperationException("Shader bundle build failed.");
    }
}

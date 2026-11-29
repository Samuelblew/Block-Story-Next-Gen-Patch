using System.Reflection;
using Blocksters.Terrain.chunk;
using HarmonyLib;

internal static class WaterFaces
{
    private static readonly FieldInfo Faces = typeof(BlockType).GetField("surfaces",
        BindingFlags.Instance | BindingFlags.NonPublic);

    public static string Install()
    {
        new Harmony("blockstory.terrain.renderer.water-faces").Patch(
            AccessTools.Method(typeof(WaterBlock), "GetSurface", new[] { typeof(BlockType), typeof(int) }),
            postfix: new HarmonyMethod(typeof(WaterFaces), nameof(KeepFace)));
        return "Agua mantem a face atras de bloco transparente.";
    }

    private static void KeepFace(WaterBlock __instance, BlockType topType, int side, ref Surface __result)
    {
        if (topType == null || !ReferenceEquals(__result, Surface.NONE))
            return;
        if (!topType.solid || topType.cullOthers || topType.liquid || topType.underwaterBlock)
            return;
        var faces = Faces.GetValue(__instance) as Surface[];
        if (faces == null || side < 0 || side >= faces.Length)
            return;
        __result = faces[side];
    }
}

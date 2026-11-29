using Blocksters.Terrain.chunk;
using UnityEngine;

internal sealed class WaterView
{
    private static readonly int Immersion = Shader.PropertyToID("_BSWaterImmersion");
    private static readonly int Surface = Shader.PropertyToID("_BSWaterSurface");
    private readonly WaterReflection reflection = new WaterReflection();
    private float amount;
    private Vector3Int lastProbeCell;
    private bool sampledSurface;
    private float nextProbe;
    private float? surfaceHeight;

    public void Update(Camera camera, System.Action<string> log)
    {
        var database = MasterDatabase.instance;
        IWorld world = database != null && database.terrain != null ? database.terrain.world : null;
        if (camera == null || world == null)
        {
            Clear();
            return;
        }
        Vector3 viewPosition = camera.transform.position;
        Vector3Int cell = Vector3Int.FloorToInt(viewPosition);
        bool submerged = InWater(world[cell.x, cell.y, cell.z]);
        if (submerged && (!sampledSurface || lastProbeCell != cell || Time.unscaledTime >= nextProbe))
        {
            sampledSurface = true;
            lastProbeCell = cell;
            nextProbe = Time.unscaledTime + 0.25f;
            surfaceHeight = FindSurface(world, cell);
        }

        amount = Mathf.MoveTowards(amount, submerged ? 1f : 0f, Time.unscaledDeltaTime * 8f);
        if (amount <= 0f)
        {
            surfaceHeight = null;
            sampledSurface = false;
        }
        float depth = surfaceHeight.HasValue ? Mathf.Max(0f, surfaceHeight.Value - viewPosition.y) : 0f;
        Shader.SetGlobalFloat(Immersion, amount);
        Shader.SetGlobalVector(Surface, new Vector4(surfaceHeight.GetValueOrDefault(), depth,
            surfaceHeight.HasValue ? 1f : 0f, 0f));
        reflection.Update(camera, world, submerged, log);
    }

    internal static bool InWater(Block block) => block.type is WaterBlock || block.type.underwaterBlock;

    private static float? FindSurface(IWorld world, Vector3Int cell)
    {
        for (int dy = 1; dy <= 48; dy++)
        {
            Block block = world[cell.x, cell.y + dy, cell.z];
            if (InWater(block))
                continue;
            return block.type.air && block.type != BlockTypes.Unknown ? cell.y + dy : (float?)null;
        }
        return null;
    }

    public void Clear()
    {
        reflection.Clear();
        amount = 0f;
        sampledSurface = false;
        surfaceHeight = null;
        Shader.SetGlobalVector(Surface, Vector4.zero);
        Shader.SetGlobalFloat(Immersion, 0f);
    }
}


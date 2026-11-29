using Blocksters.Terrain.chunk;
using Blocksters.Terrain.renderer;
using UnityEngine;
using UnityEngine.Rendering;

public sealed class PathTrace : MonoBehaviour
{
    private const int ShellCount = 3;

    private readonly Shell[] shells =
    {
        new Shell(96, 1, "_BSClip0", "_BSClipOrigin0"),
        new Shell(64, 2, "_BSClip1", "_BSClipOrigin1"),
        new Shell(48, 4, "_BSClip2", "_BSClipOrigin2")
    };

    private ComputeShader shader;
    private int kernel;
    private bool reported;
    private Camera view;

    public void SetShader(ComputeShader source)
    {
        shader = source;
        kernel = shader != null ? shader.FindKernel("Trace") : -1;
        view = GetComponent<Camera>();
    }

    public void Tick(Vector4 sky, Light key, Light player, System.Action<string> report)
    {
        if (view == null)
            return;
        var database = MasterDatabase.instance;
        IWorld world = database != null && database.terrain != null ? database.terrain.world : null;
        if (world == null)
            return;
        Vector3Int center = Vector3Int.FloorToInt(view.transform.position);
        for (int i = 0; i < ShellCount; i++)
            shells[i].Tick(world, center, PackCell);
        Publish(report);
    }

    private void Publish(System.Action<string> report)
    {
        bool ready = true;
        for (int i = 0; i < ShellCount; i++)
        {
            shells[i].Publish();
            ready &= shells[i].Ready;
        }
        Shader.SetGlobalVector("_BSClipSize", new Vector4(shells[0].Size, shells[1].Size, shells[2].Size, 0f));
        Shader.SetGlobalFloat("_BSVoxelTrace", ready ? 1f : 0f);
        if (ready && !reported)
        {
            reported = true;
            report("Raios em camadas: 96 blocos no detalhe e mais 128 na camada grossa.");
        }
    }

    public void Disable()
    {
        Shader.SetGlobalFloat("_BSVoxelTrace", 0f);
    }

    private static Color32 PackCell(IWorld world, int x, int y, int z, int cell)
    {
        return Pack(world, x + cell / 2, y + cell / 2, z + cell / 2);
    }

    private static Color32 Pack(IWorld world, int x, int y, int z)
    {
        try
        {
            Block block = world[x, y, z];
            BlockType type = block.type;
            if (type == BlockTypes.Unknown || type.air)
                return new Color32(0, 0, 0, 0);
            if (WaterView.InWater(block))
                return new Color32(36, 104, 128, 100);
            BlockLight emission = type.getLight(block);
            if (emission.R + emission.G + emission.B > 0)
            {
                return new Color32(
                    (byte)Mathf.Min(255, emission.R * 17),
                    (byte)Mathf.Min(255, emission.G * 17),
                    (byte)Mathf.Min(255, emission.B * 17),
                    255);
            }
            if (!type.solid && !type.cullOthers)
            {
                Surface plant = type.GetSurface(2, block);
                if (!plant.Visible)
                    return new Color32(0, 0, 0, 0);
                int plantHue = RYBUtil.RGBEnc2[plant.Hue & 63];
                return new Color32(
                    (byte)Mathf.Clamp(((plantHue >> 8) & 15) * 10 + 28, 0, 180),
                    (byte)Mathf.Clamp(((plantHue >> 4) & 15) * 10 + 40, 0, 180),
                    (byte)Mathf.Clamp((plantHue & 15) * 8 + 24, 0, 160),
                    120);
            }
            byte red = 150;
            byte green = 140;
            byte blue = 124;
            Surface face = type.GetSurface(2, block);
            if (face.Visible)
            {
                int hue = RYBUtil.RGBEnc2[face.Hue & 63];
                red = (byte)Mathf.Clamp(((hue >> 8) & 15) * 12 + 36, 0, 210);
                green = (byte)Mathf.Clamp(((hue >> 4) & 15) * 12 + 36, 0, 210);
                blue = (byte)Mathf.Clamp((hue & 15) * 12 + 36, 0, 210);
            }
            return new Color32(red, green, blue, 200);
        }
        catch
        {
            return new Color32(0, 0, 0, 0);
        }
    }

    private void OnDestroy()
    {
        Shader.SetGlobalFloat("_BSVoxelTrace", 0f);
        for (int i = 0; i < ShellCount; i++)
            shells[i].DestroyVolume();
    }

    private sealed class Shell
    {
        public readonly int Size;
        public readonly int Cell;
        private readonly string textureName;
        private readonly string originName;
        private Texture3D volume;
        private Color32[] voxels;
        private Color32[] spare;
        private Vector3Int origin;
        private int filledZ = -1;
        private bool uploaded;

        public Shell(int size, int cell, string textureName, string originName)
        {
            Size = size;
            Cell = cell;
            this.textureName = textureName;
            this.originName = originName;
        }

        public bool Ready => filledZ >= Size && volume != null;

        public void Tick(IWorld world, Vector3Int center, System.Func<IWorld, int, int, int, int, Color32> pack)
        {
            Ensure();
            int half = Size / 2 * Cell;
            Vector3Int desired = new Vector3Int(Snap(center.x) - half, Snap(center.y) - half, Snap(center.z) - half);
            Vector3Int delta = desired - origin;
            int limit = 4 * Cell;
            if (filledZ < 0 || delta.x * delta.x + delta.y * delta.y + delta.z * delta.z > limit * limit)
            {
                origin = desired;
                System.Array.Clear(voxels, 0, voxels.Length);
                filledZ = 0;
                uploaded = false;
            }
            else if (filledZ >= Size)
            {
                if (delta.x != 0)
                    Shift(world, 0, delta.x > 0 ? 1 : -1, pack);
                else if (delta.y != 0)
                    Shift(world, 1, delta.y > 0 ? 1 : -1, pack);
                else if (delta.z != 0)
                    Shift(world, 2, delta.z > 0 ? 1 : -1, pack);
            }
            if (filledZ >= 0 && filledZ < Size)
            {
                for (int slices = 0; slices < 4 && filledZ < Size; slices++, filledZ++)
                    FillZ(world, filledZ, pack);
                uploaded = false;
            }
            if (!uploaded)
            {
                volume.SetPixelData(voxels, 0);
                volume.Apply(false, false);
                uploaded = true;
            }
        }

        public void Publish()
        {
            if (volume == null)
                return;
            Shader.SetGlobalTexture(textureName, volume);
            Shader.SetGlobalVector(originName, new Vector4(origin.x, origin.y, origin.z, Cell));
        }

        public void DestroyVolume()
        {
            if (volume != null)
                UnityEngine.Object.Destroy(volume);
            volume = null;
            voxels = null;
        }

        private int Snap(int value) => Mathf.FloorToInt(value / (float)Cell) * Cell;

        private void Ensure()
        {
            if (voxels != null)
                return;
            voxels = new Color32[Size * Size * Size];
            volume = new Texture3D(Size, Size, Size, TextureFormat.RGBA32, false)
            {
                name = "Block Story clip " + Cell,
                hideFlags = HideFlags.HideAndDontSave,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp
            };
        }

        private void Shift(IWorld world, int axis, int direction, System.Func<IWorld, int, int, int, int, Color32> pack)
        {
            if (spare == null || spare.Length != voxels.Length)
                spare = new Color32[voxels.Length];
            for (int z = 0; z < Size; z++)
            for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                int sx = x + (axis == 0 ? direction : 0);
                int sy = y + (axis == 1 ? direction : 0);
                int sz = z + (axis == 2 ? direction : 0);
                if ((uint)sx >= Size || (uint)sy >= Size || (uint)sz >= Size)
                    continue;
                spare[Index(x, y, z)] = voxels[Index(sx, sy, sz)];
            }
            Color32[] swap = voxels;
            voxels = spare;
            spare = swap;
            if (axis == 0)
                origin.x += direction * Cell;
            else if (axis == 1)
                origin.y += direction * Cell;
            else
                origin.z += direction * Cell;
            int exposed = direction > 0 ? Size - 1 : 0;
            if (axis == 0)
                FillX(world, exposed, pack);
            else if (axis == 1)
                FillY(world, exposed, pack);
            else
                FillZ(world, exposed, pack);
            uploaded = false;
        }

        private void FillX(IWorld world, int x, System.Func<IWorld, int, int, int, int, Color32> pack)
        {
            for (int z = 0; z < Size; z++)
            for (int y = 0; y < Size; y++)
                voxels[Index(x, y, z)] = pack(world, origin.x + x * Cell, origin.y + y * Cell, origin.z + z * Cell, Cell);
        }

        private void FillY(IWorld world, int y, System.Func<IWorld, int, int, int, int, Color32> pack)
        {
            for (int z = 0; z < Size; z++)
            for (int x = 0; x < Size; x++)
                voxels[Index(x, y, z)] = pack(world, origin.x + x * Cell, origin.y + y * Cell, origin.z + z * Cell, Cell);
        }

        private void FillZ(IWorld world, int z, System.Func<IWorld, int, int, int, int, Color32> pack)
        {
            for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
                voxels[Index(x, y, z)] = pack(world, origin.x + x * Cell, origin.y + y * Cell, origin.z + z * Cell, Cell);
        }

        private int Index(int x, int y, int z) => x + Size * (y + Size * z);
    }
}

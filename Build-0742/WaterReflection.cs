using System;
using Blocksters.Terrain.chunk;
using UnityEngine;

internal sealed class WaterReflection
{
    private static readonly int Image = Shader.PropertyToID("_BSPlanarReflection");
    private static readonly int ViewProjection = Shader.PropertyToID("_BSPlanarVP");
    private static readonly int Plane = Shader.PropertyToID("_BSPlanarPlane");
    private static readonly int Rendering = Shader.PropertyToID("_BSRenderingReflection");
    private Camera camera;
    private RenderTexture target;
    private IWorld lastWorld;
    private float? height;
    private float nextRender;
    private int unseen;
    private bool published;
    private bool reported;
    private readonly float[] voteHeight = new float[8];
    private readonly int[] voteCount = new int[8];
    private readonly float[] voteDistance = new float[8];
    private readonly bool[] voteMirror = new bool[8];

    public void Update(Camera source, IWorld world, bool submerged, Action<string> log)
    {
        if (!ReferenceEquals(lastWorld, world))
        {
            Hide();
            lastWorld = world;
            height = null;
            unseen = 0;
        }
        if (Shader.GetGlobalFloat("_BSVoxelTrace") > 0.5f || Shader.GetGlobalFloat("_BSMeshRt") > 0.5f)
        {
            Hide();
            if (!reported)
            {
                log("Reflexo da agua, do gelo e do vidro segue os raios, sem a camera extra.");
                reported = true;
            }
            return;
        }
        if (submerged || source.pixelWidth < 8 || source.pixelHeight < 8)
        {
            Hide();
            unseen = 0;
            return;
        }

        float now = Time.unscaledTime;
        if (FindVisiblePlane(source, world, out float visible, out _))
        {
            height = visible;
            unseen = 0;
        }
        else if (++unseen >= 10)
            height = null;

        if (!height.HasValue)
        {
            Hide();
            return;
        }
        if (now < nextRender && (!published || (target != null && target.IsCreated())))
            return;

        try
        {
            Render(source, height.Value);
            nextRender = now + 1f / 30f;
            if (!reported)
            {
                log($"Reflexo do piso segue a superficie na vista, Y={height.Value}, textura {target.width}x{target.height}");
                reported = true;
            }
        }
        catch (Exception error)
        {
            Hide();
            nextRender = now + 2f;
            if (!reported)
            {
                log("Reflexo planar da agua indisponivel: " + error.Message);
                reported = true;
            }
        }
    }

    private bool FindVisiblePlane(Camera source, IWorld world, out float plane, out bool mirror)
    {
        plane = 0f;
        mirror = false;
        int used = 0;
        Transform view = source.transform;
        Vector3 forward = view.forward;
        Vector3 right = view.right;
        Vector3 up = view.up;
        float tanHalf = Mathf.Tan(source.fieldOfView * 0.5f * Mathf.Deg2Rad);
        float aspect = Mathf.Max(0.01f, source.aspect);
        const int columns = 7;
        const int rows = 5;
        for (int row = 0; row < rows; row++)
        for (int column = 0; column < columns; column++)
        {
            float u = (column + 0.5f) / columns * 2f - 1f;
            float v = (row + 0.5f) / rows * 2f - 1f;
            Vector3 direction = forward + right * (u * tanHalf * aspect) + up * (v * tanHalf);
            if (!SurfaceAlong(world, view.position, direction.normalized, out float surface, out float distance, out bool floor))
                continue;
            int weight = column == columns / 2 && row == rows / 2 ? 4 : 1;
            int slot = -1;
            for (int i = 0; i < used; i++)
            {
                if (Mathf.Abs(voteHeight[i] - surface) <= 0.5f)
                {
                    slot = i;
                    break;
                }
            }
            if (slot < 0)
            {
                if (used >= voteHeight.Length)
                    continue;
                slot = used++;
                voteHeight[slot] = surface;
                voteCount[slot] = 0;
                voteDistance[slot] = distance;
                voteMirror[slot] = false;
            }
            voteMirror[slot] |= floor;
            voteCount[slot] += weight;
            if (distance < voteDistance[slot])
            {
                voteDistance[slot] = distance;
                voteHeight[slot] = surface;
            }
        }
        if (used == 0)
            return false;
        int best = 0;
        for (int i = 1; i < used; i++)
        {
            if (voteCount[i] > voteCount[best] ||
                (voteCount[i] == voteCount[best] && voteDistance[i] < voteDistance[best]))
                best = i;
        }
        plane = voteHeight[best];
        mirror = voteMirror[best];
        return true;
    }

    private static bool SurfaceAlong(IWorld world, Vector3 origin, Vector3 direction, out float surface, out float distance, out bool mirror)
    {
        surface = 0f;
        distance = 0f;
        mirror = false;
        Vector3 step = direction * 0.5f;
        Vector3 position = origin;
        Vector3Int previous = new Vector3Int(int.MinValue, 0, 0);
        for (int i = 0; i < 160; i++)
        {
            position += step;
            Vector3Int cell = Vector3Int.FloorToInt(position);
            if (cell == previous)
                continue;
            previous = cell;
            Block block = world[cell.x, cell.y, cell.z];
            if (block.type == BlockTypes.Unknown)
                return false;
            if (WaterView.InWater(block) || MirrorFloor(block))
            {
                bool floor = MirrorFloor(block);
                for (int y = cell.y; y <= cell.y + 24; y++)
                {
                    Block above = world[cell.x, y + 1, cell.z];
                    bool same = floor ? MirrorFloor(above) : WaterView.InWater(above);
                    if (same)
                        continue;
                    if (above.type == BlockTypes.Unknown || (floor ? above.type.solid : !above.type.air))
                        return false;
                    surface = y + 1f;
                    distance = (position - origin).magnitude + (y - cell.y);
                    mirror = floor;
                    return true;
                }
                return false;
            }
            if (block.type.solid)
                return false;
        }
        return false;
    }

    private static bool MirrorFloor(Block block)
    {
        if (block.type == null || block.type == BlockTypes.Unknown || !block.type.solid)
            return false;
        return block.IsIce || block.type.digSound == BlockType.DigSound.Glass;
    }

    private void Render(Camera source, float y)
    {
        if (camera == null)
        {
            var helper = new GameObject("Block Story Water Reflection") { hideFlags = HideFlags.HideAndDontSave };
            camera = helper.AddComponent<Camera>();
            camera.enabled = false;
        }
        int width = Mathf.Min(480, Mathf.Max(1, source.pixelWidth / 4));
        int height = Mathf.Max(1, Mathf.RoundToInt(width / source.aspect));
        if (height > 270)
        {
            height = 270;
            width = Mathf.Max(1, Mathf.RoundToInt(height * source.aspect));
        }
        if (target == null || target.width != width || target.height != height)
        {
            ReleaseTarget();
            target = new RenderTexture(width, height, 24, RenderTextureFormat.Default)
            {
                name = "Block Story planar water reflection",
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
        }
        if (!target.IsCreated() && !target.Create())
            throw new InvalidOperationException("Falha ao criar a textura do reflexo.");

        camera.CopyFrom(source);
        camera.enabled = false;
        camera.targetTexture = target;
        camera.rect = new Rect(0f, 0f, 1f, 1f);
        camera.allowMSAA = false;
        camera.allowHDR = false;
        camera.depthTextureMode = DepthTextureMode.None;
        camera.useOcclusionCulling = false;
        camera.clearFlags = source.clearFlags == CameraClearFlags.Skybox ? CameraClearFlags.Skybox : CameraClearFlags.SolidColor;
        Matrix4x4 mirror = Matrix4x4.identity;
        mirror.m11 = -1f;
        mirror.m13 = 2f * y;
        Transform view = source.transform;
        camera.transform.SetPositionAndRotation(mirror.MultiplyPoint3x4(view.position),
            Quaternion.LookRotation(mirror.MultiplyVector(view.forward), mirror.MultiplyVector(view.up)));
        Matrix4x4 reflectedView = source.worldToCameraMatrix * mirror;
        camera.worldToCameraMatrix = reflectedView;
        Vector3 clipPoint = reflectedView.MultiplyPoint3x4(new Vector3(0f, y + 0.03f, 0f));
        Vector3 clipNormal = reflectedView.MultiplyVector(Vector3.up).normalized;
        var clipPlane = new Vector4(clipNormal.x, clipNormal.y, clipNormal.z, -Vector3.Dot(clipPoint, clipNormal));
        camera.projectionMatrix = source.CalculateObliqueMatrix(clipPlane);
        camera.ResetCullingMatrix();

        bool previousCulling = GL.invertCulling;
        float mesh = Shader.GetGlobalFloat("_BSMeshRt");
        try
        {
            GL.invertCulling = !previousCulling;
            Shader.SetGlobalFloat(Rendering, 1f);
            Shader.SetGlobalFloat("_BSMeshRt", 0f);
            camera.Render();
        }
        finally
        {
            Shader.SetGlobalFloat("_BSMeshRt", mesh);
            Shader.SetGlobalFloat(Rendering, 0f);
            GL.invertCulling = previousCulling;
        }
        Shader.SetGlobalTexture(Image, target);
        Shader.SetGlobalMatrix(ViewProjection, GL.GetGPUProjectionMatrix(camera.projectionMatrix, true) * reflectedView);
        Shader.SetGlobalVector(Plane, new Vector4(y, 1f, 0f, 0f));
        published = true;
    }

    private void Hide()
    {
        if (published)
            Shader.SetGlobalVector(Plane, Vector4.zero);
        published = false;
    }

    private void ReleaseTarget()
    {
        if (camera != null)
            camera.targetTexture = null;
        if (target == null)
            return;
        target.Release();
        UnityEngine.Object.Destroy(target);
        target = null;
    }

    public void Clear()
    {
        Hide();
        lastWorld = null;
        height = null;
        unseen = 0;
        nextRender = 0f;
        if (target != null)
            Shader.SetGlobalTexture(Image, null);
        ReleaseTarget();
        if (camera != null)
            UnityEngine.Object.Destroy(camera.gameObject);
        camera = null;
    }
}

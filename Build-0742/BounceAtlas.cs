using System;
using Blocksters.Terrain.chunk;
using UnityEngine;

internal sealed class BounceAtlas
{
    internal const int TileCells = 12;
    internal const int PageWidth = TileCells + 2;
    internal const int ImageColumns = 16;
    private const int VerticalPages = 5;
    private readonly int side;
    private readonly int imageProperty;
    private readonly int tableProperty;
    private readonly int settingsProperty;
    private readonly Color[] entries;
    private readonly float[] refresh;
    private readonly Vector3Int[] attempted;
    private readonly float[] retry;
    private Texture2D image;
    private Texture2D table;
    private Texture2D upload;

    public int Step { get; }
    public int Span => Step * TileCells;

    public BounceAtlas(string suffix, int side, int step)
    {
        this.side = side;
        Step = step;
        imageProperty = Shader.PropertyToID("_BSBounceImage" + suffix);
        tableProperty = Shader.PropertyToID("_BSBounceTable" + suffix);
        settingsProperty = Shader.PropertyToID("_BSBounceSettings" + suffix);
        int slots = side * side * VerticalPages;
        entries = new Color[slots];
        refresh = new float[slots];
        attempted = new Vector3Int[slots];
        retry = new float[slots];
    }

    public bool TrySelect(IWorld world, Vector3Int position, float now, bool missingOnly, int radius, out Vector3Int selected)
    {
        Vector3Int center = Key(position);
        float best = float.PositiveInfinity;
        selected = default;
        int horizontalRadius = side / 2;
        int verticalRadius = VerticalPages / 2;
        int limit = Math.Max(0, radius);
        for (int y = -verticalRadius; y <= verticalRadius; y++)
        for (int z = -horizontalRadius; z <= horizontalRadius; z++)
        for (int x = -horizontalRadius; x <= horizontalRadius; x++)
        {
            if (Math.Max(Math.Abs(x), Math.Max(Math.Abs(y), Math.Abs(z))) > limit)
                continue;
            var key = center + new Vector3Int(x, y, z);
            int slot = Slot(key);
            bool valid = Matches(entries[slot], key);
            if (valid && (missingOnly || now < refresh[slot]))
                continue;
            if (now < retry[slot] && attempted[slot] == key)
                continue;
            Vector3 midpoint = (Vector3)key * Span + Vector3.one * (Span * 0.5f);
            float distance = (midpoint - position).sqrMagnitude;
            float priority = valid ? distance / (1f + (now - refresh[slot]) * 1.5f) : distance;
            if (priority >= best)
                continue;
            if (!Available(world, key))
            {
                retry[slot] = now + 0.75f;
                attempted[slot] = key;
                continue;
            }
            best = priority;
            selected = key;
        }
        return best < float.PositiveInfinity;
    }

    public void Publish(Vector3Int key, Color32[] pixels, float now)
    {
        if (image == null)
        {
            int rows = (entries.Length + ImageColumns - 1) / ImageColumns;
            image = Create(ImageColumns * PageWidth, rows * PageWidth * PageWidth * 2,
                TextureFormat.RGBA32, FilterMode.Bilinear);
            image.Apply(false, true);
            table = Create(side * side, VerticalPages, TextureFormat.RGBAFloat, FilterMode.Point);
            upload = Create(PageWidth, PageWidth * PageWidth * 2, TextureFormat.RGBA32, FilterMode.Point);
            Shader.SetGlobalTexture(imageProperty, image);
            Shader.SetGlobalTexture(tableProperty, table);
            Shader.SetGlobalVector(settingsProperty, new Vector4(Step, side, VerticalPages, rows));
        }
        int slot = Slot(key);
        upload.SetPixels32(pixels);
        upload.Apply(false);
        Graphics.CopyTexture(upload, 0, 0, 0, 0, upload.width, upload.height, image, 0, 0,
            slot % ImageColumns * upload.width, slot / ImageColumns * upload.height);
        float born = Matches(entries[slot], key) ? entries[slot].a : now + 1f;
        entries[slot] = new Color(key.x, key.y, key.z, born);
        refresh[slot] = now + (Step == 1 ? 0.85f : 7f);
        table.SetPixels(entries);
        table.Apply(false);
    }

    public void Invalidate(Vector3Int position)
    {
        const int influence = 5;
        Vector3Int low = Key(position - Vector3Int.one * (influence * Step));
        Vector3Int high = Key(position + Vector3Int.one * (influence * Step));
        for (int y = low.y; y <= high.y; y++)
        for (int z = low.z; z <= high.z; z++)
        for (int x = low.x; x <= high.x; x++)
        {
            var key = new Vector3Int(x, y, z);
            int slot = Slot(key);
            if (Matches(entries[slot], key))
                refresh[slot] = 0f;
        }
    }

    public void Clear()
    {
        if (image == null)
            return;
        Shader.SetGlobalVector(settingsProperty, Vector4.zero);
        Shader.SetGlobalTexture(imageProperty, null);
        Shader.SetGlobalTexture(tableProperty, null);
        UnityEngine.Object.Destroy(image);
        UnityEngine.Object.Destroy(table);
        UnityEngine.Object.Destroy(upload);
        image = table = upload = null;
        Array.Clear(entries, 0, entries.Length);
        Array.Clear(refresh, 0, refresh.Length);
        Array.Clear(retry, 0, retry.Length);
    }

    private bool Available(IWorld world, Vector3Int key)
    {
        Vector3Int corner = key * Span + Vector3Int.one * (Span / 4);
        int spacing = Span / 2;
        for (int y = 0; y < 2; y++)
        for (int z = 0; z < 2; z++)
        for (int x = 0; x < 2; x++)
        {
            if (world[corner.x + x * spacing, corner.y + y * spacing, corner.z + z * spacing].type != BlockTypes.Unknown)
                return true;
        }
        return false;
    }

    private Vector3Int Key(Vector3Int position) => Vector3Int.FloorToInt((Vector3)position / Span);

    private int Slot(Vector3Int key) =>
        Wrap(key.x, side) + Wrap(key.z, side) * side + Wrap(key.y, VerticalPages) * side * side;

    private static int Wrap(int index, int length) => (index % length + length) % length;
    private static bool Matches(Color entry, Vector3Int key) =>
        entry.a > 0f && entry.r == key.x && entry.g == key.y && entry.b == key.z;

    private static Texture2D Create(int width, int height, TextureFormat format, FilterMode filter) =>
        new Texture2D(width, height, format, false, true)
        {
            name = "Block Story diffuse light pages",
            hideFlags = HideFlags.HideAndDontSave,
            wrapMode = TextureWrapMode.Clamp,
            filterMode = filter
        };
}

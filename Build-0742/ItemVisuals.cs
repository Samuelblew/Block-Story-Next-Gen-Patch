using System;
using System.Collections.Generic;
using Blocksters.Terrain.chunk;
using HarmonyLib;
using UnityEngine;

// Itens caidos como no Minecraft:
//  - o icone 2D (sprite da NGUI virado para a camera) vira um objeto 3D: o icone
//    extrudado com 1/16 de espessura, bordas pixel a pixel (ItemModelGenerator);
//  - gira em torno de Y a ~57 graus/s e flutua 0,1 bloco (como o ItemEntityRenderer);
//  - montes mostram copias empilhadas (1, 2, 3, 4, 5 conforme a quantidade) em vez
//    do numero;
//  - a luz e a do bloco onde o item esta (item na caverna fica escuro).
// Blocos (BlockLoot) ja sao um cubinho 3D: so ganham o giro, a flutuacao e as copias.
internal static class ItemVisuals
{
    public static Shader Shader;
    public static bool On;

    private const float ItemSize = 0.5f;          // icone de 16 px = meio bloco
    private const float Thickness = ItemSize / 16f;

    private static readonly Dictionary<string, Mesh> meshes = new Dictionary<string, Mesh>();
    private static readonly Dictionary<Texture, Material> materials = new Dictionary<Texture, Material>();
    private static readonly List<Visual> visuals = new List<Visual>();
    private static readonly int LightId = Shader.PropertyToID("_Light");
    private static readonly int ColorId = Shader.PropertyToID("_Color");
    private static MaterialPropertyBlock block;

    private sealed class Visual
    {
        public Loot Loot;
        public Transform Anchor;          // onde as copias ficam (gira e flutua)
        public Mesh Mesh;
        public Material Material;
        public Material[] CubeMaterials;  // bloco: materiais do cubinho
        public Color Tint = Color.white;
        public readonly List<Renderer> Renderers = new List<Renderer>();
        public int Copies;
        public Vector3 Base;
    }

    // O shader chega depois (bundle carregado mais tarde): sem ele, nada muda.
    public static void Install(Harmony h, BepInEx.Logging.ManualLogSource log)
    {
        try
        {
            h.Patch(AccessTools.Method(typeof(Loot), "Start"), postfix: new HarmonyMethod(typeof(ItemVisuals), nameof(AfterStart)));
            On = true;
        }
        catch (Exception e)
        {
            log.LogWarning("Itens 3D: " + e.Message);
        }
    }

    private static void AfterStart(Loot __instance)
    {
        try
        {
            Apply(__instance);
        }
        catch (Exception e)
        {
            ItemTweaks.Log?.LogWarning("Itens 3D: " + __instance.name + ": " + e.Message);
        }
    }

    private static void Apply(Loot loot)
    {
        if (Shader == null || !Shader.isSupported || !ItemTweaks.SinglePlayer)
            return;
        Transform root = loot.transform;
        var visual = new Visual { Loot = loot };
        LootHowering hover = root.GetComponentInChildren<LootHowering>(true);
        if (loot is BlockLoot)
        {
            // Cubinho do jogo: copias do proprio cubo.
            if (hover == null)
                return;
            var cube = hover.GetComponent<MeshFilter>();
            var cubeRenderer = hover.GetComponent<MeshRenderer>();
            if (cube == null || cubeRenderer == null)
                return;
            visual.Anchor = hover.transform;
            visual.Mesh = cube.sharedMesh;
            visual.CubeMaterials = cubeRenderer.sharedMaterials;
            visual.Renderers.Add(cubeRenderer);
            HideCount(root);
        }
        else
        {
            UISprite icon = root.GetComponentInChildren<UISprite>(true);
            if (icon == null || icon.atlas == null || hover == null)
                return;
            Texture texture = icon.atlas.texture;
            if (texture == null)
                return;
            Rect uv = icon.outerUV;
            Mesh mesh = MeshFor(texture, uv);
            if (mesh == null)
                return;
            // O icone e o numero (e a barra de durabilidade) somem: o 3D os substitui.
            Transform spriteNode = icon.transform.parent != null ? icon.transform.parent : icon.transform;
            var anchor = new GameObject("Item 3D").transform;
            anchor.SetParent(hover.transform, false);
            anchor.localPosition = spriteNode.localPosition;
            anchor.localRotation = Quaternion.identity;
            // A escala do pai (icone NGUI em pixels) nao vale para o 3D.
            Vector3 parentScale = hover.transform.lossyScale;
            anchor.localScale = new Vector3(1f / Mathf.Max(parentScale.x, 1e-4f), 1f / Mathf.Max(parentScale.y, 1e-4f), 1f / Mathf.Max(parentScale.z, 1e-4f));
            spriteNode.gameObject.SetActive(false);
            visual.Anchor = anchor;
            visual.Mesh = mesh;
            visual.Material = MaterialFor(texture);
            visual.Tint = icon.color;
        }
        // Giro e flutuacao do Minecraft: 1 rad/s, 0,1 bloco, fase aleatoria.
        hover.enableRotating = true;
        hover.rotationAmount = 57.3f;
        hover.bobDistance = new Vector2(0f, 0.1f);
        hover.bobSpeed = 1f;
        hover.howerFromStart = true;
        hover.transform.localRotation = Quaternion.Euler(0f, UnityEngine.Random.Range(0f, 360f), 0f);
        visual.Base = visual.Anchor.localPosition;
        visuals.Add(visual);
        Refresh(visual, true);
    }

    private static void HideCount(Transform root)
    {
        foreach (var label in root.GetComponentsInChildren<UILabel>(true))
            label.gameObject.SetActive(false);
    }

    // Quantas copias mostrar, como o Minecraft (para montes de ate 64).
    private static int CopiesFor(Loot loot)
    {
        InvBaseItem item = loot.item;
        int count = item != null && item.durability > 1 ? (loot.count - 1) / item.durability + 1 : loot.count;
        if (count > 48) return 5;
        if (count > 32) return 4;
        if (count > 16) return 3;
        if (count > 1) return 2;
        return 1;
    }

    // Deslocamentos fixos das copias (o Minecraft sorteia por item; aqui por indice).
    private static readonly Vector3[] Offsets =
    {
        Vector3.zero,
        new Vector3(0.06f, 0.05f, -0.07f),
        new Vector3(-0.07f, 0.09f, 0.05f),
        new Vector3(0.05f, 0.13f, 0.08f),
        new Vector3(-0.05f, 0.03f, -0.09f)
    };

    private static void Refresh(Visual v, bool force)
    {
        int copies = CopiesFor(v.Loot);
        if (!force && copies == v.Copies)
            return;
        // Blocos: o renderer 0 e o cubo original (fica); itens: todos sao nossos.
        int keep = v.CubeMaterials != null ? 1 : 0;
        for (int i = v.Renderers.Count - 1; i >= keep; i--)
        {
            if (v.Renderers[i] != null)
                UnityEngine.Object.Destroy(v.Renderers[i].gameObject);
            v.Renderers.RemoveAt(i);
        }
        v.Copies = copies;
        for (int i = keep; i < copies; i++)
        {
            var go = new GameObject(v.CubeMaterials != null ? "Copia" : "Item");
            go.transform.SetParent(v.Anchor, false);
            go.transform.localPosition = Offsets[i] / Mathf.Max(v.Anchor.lossyScale.x, 1e-4f);
            go.transform.localRotation = Quaternion.Euler(0f, i * 23f, 0f);
            go.AddComponent<MeshFilter>().sharedMesh = v.Mesh;
            var r = go.AddComponent<MeshRenderer>();
            if (v.CubeMaterials != null)
                r.sharedMaterials = v.CubeMaterials;
            else
                r.sharedMaterial = v.Material;
            r.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            r.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
            v.Renderers.Add(r);
        }
        UpdateLight(v);
    }

    // Luz do bloco onde o item esta, como o Minecraft (getLightColor na posicao).
    private static void UpdateLight(Visual v)
    {
        if (v.CubeMaterials != null)
            return;   // o cubinho usa o shader do jogo/mod
        IWorld world = MasterDatabase.instance != null && MasterDatabase.instance.terrain != null ? MasterDatabase.instance.terrain.world : null;
        Color light = Color.white;
        float sky = 1f;
        if (world != null)
        {
            Vector3 p = v.Loot.transform.position + Vector3.up * 0.25f;
            Block b = world[Mathf.FloorToInt(p.x), Mathf.FloorToInt(p.y), Mathf.FloorToInt(p.z)];
            if (b.type != null && b.type != BlockTypes.Unknown)
            {
                BlockLight l = b.light;
                sky = l.S / 15f;
                Color sun = DayTimeManager.instance != null ? DayTimeManager.instance.realSun : new Color(0.8f, 0.8f, 0.8f);
                light = new Color(
                    Mathf.Max(l.R / 15f, sky * sun.r),
                    Mathf.Max(l.G / 15f, sky * sun.g),
                    Mathf.Max(l.B / 15f, sky * sun.b)) * 1.15f;
                light += new Color(0.04f, 0.04f, 0.05f);
            }
        }
        light.a = sky;
        if (block == null)
            block = new MaterialPropertyBlock();
        block.SetColor(LightId, light);
        block.SetColor(ColorId, v.Tint);
        foreach (var r in v.Renderers)
            if (r != null)
                r.SetPropertyBlock(block);
    }

    // Chamado pelo ItemKeeper: copias quando a quantidade muda e luz do lugar.
    public static void Tick()
    {
        for (int i = visuals.Count - 1; i >= 0; i--)
        {
            Visual v = visuals[i];
            if (v.Loot == null || v.Anchor == null)
            {
                visuals.RemoveAt(i);
                continue;
            }
            Refresh(v, false);
            UpdateLight(v);
        }
    }

    private static Material MaterialFor(Texture texture)
    {
        if (materials.TryGetValue(texture, out Material m) && m != null)
            return m;
        m = new Material(Shader) { name = "Item 3D", mainTexture = texture, hideFlags = HideFlags.DontSave };
        materials[texture] = m;
        return m;
    }

    // Icone extrudado: frente e verso com o icone inteiro (o recorte pelo alfa faz o
    // contorno) e paredes so nas bordas dos pixels opacos, cada uma com a cor do pixel.
    private static Mesh MeshFor(Texture texture, Rect uv)
    {
        string key = texture.GetInstanceIDSafe() + ":" + uv.x.ToString("R") + ":" + uv.y.ToString("R") + ":" + uv.width.ToString("R") + ":" + uv.height.ToString("R");
        if (meshes.TryGetValue(key, out Mesh cached))
            return cached;
        int w = Mathf.Max(1, Mathf.RoundToInt(uv.width * texture.width));
        int h = Mathf.Max(1, Mathf.RoundToInt(uv.height * texture.height));
        Color32[] pixels = ReadPixels(texture, uv, w, h);
        if (pixels == null)
        {
            meshes[key] = null;
            return null;
        }
        int g = Mathf.Max(1, Mathf.CeilToInt(Mathf.Max(w, h) / 32f));
        int cw = Mathf.CeilToInt(w / (float)g), ch = Mathf.CeilToInt(h / (float)g);
        var solid = new bool[cw, ch];
        for (int cx = 0; cx < cw; cx++)
            for (int cy = 0; cy < ch; cy++)
            {
                int px = Mathf.Min(w - 1, cx * g + g / 2), py = Mathf.Min(h - 1, cy * g + g / 2);
                solid[cx, cy] = pixels[px + py * w].a > 127;
            }
        float size = ItemSize / Mathf.Max(w, h);
        float halfW = w * size * 0.5f, halfH = h * size * 0.5f, t = Thickness * 0.5f;
        float cell = g * size;
        var verts = new List<Vector3>();
        var norms = new List<Vector3>();
        var uvs = new List<Vector2>();
        var tris = new List<int>();
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 n, Vector2 ua, Vector2 ub, Vector2 uc, Vector2 ud)
        {
            int s = verts.Count;
            verts.Add(a); verts.Add(b); verts.Add(c); verts.Add(d);
            for (int k = 0; k < 4; k++) norms.Add(n);
            uvs.Add(ua); uvs.Add(ub); uvs.Add(uc); uvs.Add(ud);
            tris.Add(s); tris.Add(s + 1); tris.Add(s + 2);
            tris.Add(s); tris.Add(s + 2); tris.Add(s + 3);
        }
        Vector2 u00 = new Vector2(uv.xMin, uv.yMin), u10 = new Vector2(uv.xMax, uv.yMin);
        Vector2 u11 = new Vector2(uv.xMax, uv.yMax), u01 = new Vector2(uv.xMin, uv.yMax);
        Quad(new Vector3(-halfW, -halfH, -t), new Vector3(-halfW, halfH, -t), new Vector3(halfW, halfH, -t), new Vector3(halfW, -halfH, -t),
            Vector3.back, u00, u01, u11, u10);
        Quad(new Vector3(halfW, -halfH, t), new Vector3(halfW, halfH, t), new Vector3(-halfW, halfH, t), new Vector3(-halfW, -halfH, t),
            Vector3.forward, u10, u11, u01, u00);
        for (int cx = 0; cx < cw; cx++)
            for (int cy = 0; cy < ch; cy++)
            {
                if (!solid[cx, cy])
                    continue;
                float x0 = -halfW + cx * cell, x1 = Mathf.Min(halfW, x0 + cell);
                float y0 = -halfH + cy * cell, y1 = Mathf.Min(halfH, y0 + cell);
                Vector2 c = new Vector2(uv.xMin + (cx + 0.5f) * g / w * uv.width, uv.yMin + (cy + 0.5f) * g / h * uv.height);
                if (cx == 0 || !solid[cx - 1, cy])
                    Quad(new Vector3(x0, y0, t), new Vector3(x0, y1, t), new Vector3(x0, y1, -t), new Vector3(x0, y0, -t), Vector3.left, c, c, c, c);
                if (cx == cw - 1 || !solid[cx + 1, cy])
                    Quad(new Vector3(x1, y0, -t), new Vector3(x1, y1, -t), new Vector3(x1, y1, t), new Vector3(x1, y0, t), Vector3.right, c, c, c, c);
                if (cy == 0 || !solid[cx, cy - 1])
                    Quad(new Vector3(x0, y0, -t), new Vector3(x1, y0, -t), new Vector3(x1, y0, t), new Vector3(x0, y0, t), Vector3.down, c, c, c, c);
                if (cy == ch - 1 || !solid[cx, cy + 1])
                    Quad(new Vector3(x0, y1, t), new Vector3(x1, y1, t), new Vector3(x1, y1, -t), new Vector3(x0, y1, -t), Vector3.up, c, c, c, c);
            }
        var mesh = new Mesh { name = "Item 3D", hideFlags = HideFlags.DontSave };
        if (verts.Count > 65000)
            mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
        mesh.SetVertices(verts);
        mesh.SetNormals(norms);
        mesh.SetUVs(0, uvs);
        mesh.SetTriangles(tris, 0);
        mesh.RecalculateBounds();
        meshes[key] = mesh;
        return mesh;
    }

    // O atlas da NGUI nao e legivel na CPU: copia o recorte do icone por GPU.
    private static Color32[] ReadPixels(Texture texture, Rect uv, int w, int h)
    {
        RenderTexture previous = RenderTexture.active;
        RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
        try
        {
            Graphics.Blit(texture, rt, new Vector2(uv.width, uv.height), new Vector2(uv.x, uv.y));
            RenderTexture.active = rt;
            var read = new Texture2D(w, h, TextureFormat.RGBA32, false, true);
            read.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            read.Apply(false);
            Color32[] pixels = read.GetPixels32();
            UnityEngine.Object.Destroy(read);
            return pixels;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(rt);
        }
    }

    private static string GetInstanceIDSafe(this Texture texture) => texture.name + "#" + texture.width + "x" + texture.height + "#" + texture.GetHashCode();
}

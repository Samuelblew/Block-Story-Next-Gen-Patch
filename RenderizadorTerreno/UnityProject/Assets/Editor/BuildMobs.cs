using System.IO;
using UnityEditor;
using UnityEngine;

// Mobs proprios do mod (bundle "blockstory-mobs"). Cada mob: FBX + textura em
// Assets/Mobs/<Nome>/, montado aqui num prefab so com a arte (o mod coloca a arte
// sobre um mob do jogo, que da IA, vida, som e balanceamento).
public static class BuildMobs
{
    public const string SpiffoDir = "Assets/Mobs/Spiffo";
    public const string SpiffoIcon = SpiffoDir + "/Spiffo_Icone.png";
    public const string SpiffoPrefab = SpiffoDir + "/Spiffo.prefab";

    public static void PrepareAll()
    {
        PrepareSpiffo();
        var icon = (TextureImporter)AssetImporter.GetAtPath(SpiffoIcon);
        icon.textureType = TextureImporterType.Default;
        icon.mipmapEnabled = false;
        icon.alphaIsTransparency = true;
        icon.wrapMode = TextureWrapMode.Clamp;
        icon.npotScale = TextureImporterNPOTScale.None;
        icon.textureCompression = TextureImporterCompression.Uncompressed;
        icon.SaveAndReimport();
        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();
    }

    // Cor do Blender (linear) -> cor do material (sRGB).
    private static Color FromBlender(float r, float g, float b) =>
        new Color(Mathf.LinearToGammaSpace(r), Mathf.LinearToGammaSpace(g), Mathf.LinearToGammaSpace(b), 1f);

    // Shader toon do mod (Assets/MobToon.shader). unlit = cor pura, sem luz e sem contorno.
    private static Material MakeMaterial(string path, Texture2D tex, Color color, bool unlit)
    {
        var shader = AssetDatabase.LoadAssetAtPath<Shader>("Assets/MobToon.shader");
        var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (mat == null)
        {
            mat = new Material(shader);
            AssetDatabase.CreateAsset(mat, path);
        }
        mat.shader = shader;
        if (tex == null)
        {
            // Cor solida vira textura: se o jogo repintar _Color de branco, a cor fica.
            string tp = path.Replace(".mat", "_Cor.png");
            var t = new Texture2D(4, 4, TextureFormat.RGB24, false);
            var px = new Color[16];
            for (int i = 0; i < 16; i++) px[i] = color;
            t.SetPixels(px);
            File.WriteAllBytes(tp, t.EncodeToPNG());
            AssetDatabase.ImportAsset(tp);
            tex = AssetDatabase.LoadAssetAtPath<Texture2D>(tp);
            color = Color.white;
        }
        mat.SetTexture("_MainTex", tex);
        mat.SetColor("_Color", color);
        mat.SetFloat("_OutlineWidth", 0.004f);
        mat.SetFloat("_BSUnlit", unlit ? 1f : 0f);
        EditorUtility.SetDirty(mat);
        return mat;
    }

    // Normal esferica do toon (Blender: Generated - 0.5) na tangente, que segue os ossos.
    private static Mesh WithSphereNormals(Mesh source, string path)
    {
        AssetDatabase.DeleteAsset(path);
        Mesh m = Object.Instantiate(source);
        Vector3[] v = m.vertices;
        Vector3 c = m.bounds.center, e = m.bounds.extents;
        var t = new Vector4[v.Length];
        for (int i = 0; i < v.Length; i++)
        {
            Vector3 d = v[i] - c;
            d = new Vector3(d.x / e.x, d.y / e.y, d.z / e.z).normalized;
            t[i] = new Vector4(d.x, d.y, d.z, 1f);
        }
        m.tangents = t;
        AssetDatabase.CreateAsset(m, path);
        return m;
    }

    private static void PrepareSpiffo()
    {
        string fbx = SpiffoDir + "/Spiffo.fbx";
        var importer = (ModelImporter)AssetImporter.GetAtPath(fbx);
        if (importer == null)
            throw new FileNotFoundException(fbx);
        importer.animationType = ModelImporterAnimationType.Legacy;   // o jogo usa Animation (legado)
        importer.importAnimation = true;
        importer.animationCompression = ModelImporterAnimationCompression.KeyframeReduction;
        importer.materialImportMode = ModelImporterMaterialImportMode.None;
        importer.globalScale = 1f;
        importer.importBlendShapes = true;
        importer.isReadable = true;
        importer.SaveAndReimport();
        // Nomes do jogo ("Spiffo_rig|Idle" -> "Idle") e quem repete.
        var clips = importer.defaultClipAnimations;
        foreach (var c in clips)
        {
            c.name = c.takeName.Substring(c.takeName.LastIndexOf('|') + 1);
            bool loop = c.name == "Idle" || c.name == "Walk" || c.name == "Run" || c.name.StartsWith("Swim");
            c.wrapMode = loop ? WrapMode.Loop : WrapMode.Once;
            c.loopTime = loop;
        }
        importer.clipAnimations = clips;
        importer.SaveAndReimport();

        var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(SpiffoDir + "/Spiffo_Albedo.png");
        // Corpo: toon. Olhos/dentes/lingua: no Blender a cor ia direto para a saida (sem luz).
        var corpo = MakeMaterial(SpiffoDir + "/Spiffo_Corpo.mat", tex, Color.white, false);
        var olho = MakeMaterial(SpiffoDir + "/Spiffo_Olho.mat", null, FromBlender(0.555f, 0.555f, 0.555f), true);
        var pupila = MakeMaterial(SpiffoDir + "/Spiffo_Pupila.mat", null, FromBlender(0.021f, 0.012f, 0.008f), true);
        var dentes = MakeMaterial(SpiffoDir + "/Spiffo_Dentes.mat", null, FromBlender(0.555f, 0.555f, 0.555f), true);
        var lingua = MakeMaterial(SpiffoDir + "/Spiffo_Lingua.mat", null, FromBlender(0.205f, 0.06f, 0.04f), true);

        var model = AssetDatabase.LoadAssetAtPath<GameObject>(fbx);
        var go = (GameObject)PrefabUtility.InstantiatePrefab(model);
        go.name = "Spiffo";
        foreach (var r in go.GetComponentsInChildren<Renderer>(true))
        {
            int n = r.sharedMaterials.Length;
            var mats = new Material[Mathf.Max(1, n)];
            string name = r.gameObject.name;
            var skinned = r as SkinnedMeshRenderer;
            Mesh mesh = skinned != null ? skinned.sharedMesh : r.GetComponent<MeshFilter>().sharedMesh;
            // Olho: a parte grande e a pupila, a pequena e o brilho (a ordem no Unity varia).
            int big = 0;
            for (int i = 1; i < mesh.subMeshCount; i++)
                if (mesh.GetIndexCount(i) > mesh.GetIndexCount(big)) big = i;
            if (name.StartsWith("Body") && skinned != null)
                mesh = skinned.sharedMesh = WithSphereNormals(mesh, SpiffoDir + "/Spiffo_Body.asset");
            string parts = "";
            for (int i = 0; i < mesh.subMeshCount; i++) parts += " " + mesh.GetIndexCount(i) / 3;
            Debug.Log("BuildMobs: " + name + " triangulos por parte" + parts + ", pupila = " + big + ", vertices " + mesh.vertexCount);
            for (int i = 0; i < mats.Length; i++)
            {
                if (name.StartsWith("Body")) mats[i] = corpo;
                else if (name.StartsWith("Sphere")) mats[i] = i == big ? pupila : olho;
                else if (name.StartsWith("Teeth")) mats[i] = dentes;
                else if (name.StartsWith("Tongue")) mats[i] = lingua;
                else mats[i] = corpo;
            }
            r.sharedMaterials = mats;
            if (r is SkinnedMeshRenderer smr)
            {
                smr.updateWhenOffscreen = true;
                smr.quality = SkinQuality.Bone4;
            }
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
            r.receiveShadows = true;
        }
        var anim = go.GetComponent<Animation>();
        if (anim == null) anim = go.AddComponent<Animation>();
        anim.playAutomatically = false;
        anim.cullingType = AnimationCullingType.AlwaysAnimate;
        string names = "";
        foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(fbx))
            if (asset is AnimationClip clip && !clip.name.StartsWith("__preview"))
            {
                if (anim.GetClip(clip.name) == null) anim.AddClip(clip, clip.name);
                names += " " + clip.name + "(" + clip.length.ToString("0.00") + "s " + clip.wrapMode + " legado=" + clip.legacy + ")";
            }
        anim.clip = anim.GetClip("Idle");
        Debug.Log("BuildMobs: clipes" + names);
        PrefabUtility.SaveAsPrefabAsset(go, SpiffoPrefab);
        Object.DestroyImmediate(go);
        Debug.Log("BuildMobs: Spiffo pronto em " + SpiffoPrefab);
    }
}

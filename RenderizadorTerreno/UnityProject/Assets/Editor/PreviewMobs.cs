using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

// Foto do mob com o shader do mod, fora do jogo (rodar em batchmode SEM -nographics):
//   Unity.exe -batchmode -quit -projectPath ... -executeMethod PreviewMobs.Run
public static class PreviewMobs
{
    public static void Run()
    {
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene);
        BuildMobs.PrepareAll();
        var go = (GameObject)Object.Instantiate(AssetDatabase.LoadAssetAtPath<GameObject>(BuildMobs.SpiffoPrefab));
        Bounds all = default;
        bool first = true;
        foreach (var r in go.GetComponentsInChildren<Renderer>())
        {
            string mats = "";
            foreach (var m in r.sharedMaterials)
                mats += " " + (m == null ? "nulo" : m.name + " " + m.shader.name + " suportado=" + m.shader.isSupported + " cor=" + m.GetColor("_Color"));
            Debug.Log("PreviewMobs: " + r.name + " " + r.bounds.min.ToString("F3") + " " + r.bounds.max.ToString("F3") + mats);
            if (first) { all = r.bounds; first = false; } else all.Encapsulate(r.bounds);
        }
        var sun = new GameObject("sol").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.shadows = LightShadows.Soft;
        sun.transform.rotation = Quaternion.Euler(45f, 160f, 0f);
        Vector3 d = -sun.transform.forward;
        Shader.SetGlobalVector("_BSSkyLight", new Vector4(d.x, d.y, d.z, 1f));
        var cam = new GameObject("camera").AddComponent<Camera>();
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = Color.gray;
        cam.nearClipPlane = 0.05f;
        cam.renderingPath = RenderingPath.Forward;
        Shot(cam, all.center + new Vector3(1.2f, 0.5f, 3.4f), all.center, 35f, "preview_frente.png");
        Shot(cam, all.center + new Vector3(1.2f, 0.5f, -3.4f), all.center, 35f, "preview_costas.png");
        // Um quadro de cada animacao.
        var an = go.GetComponent<Animation>();
        foreach (var pose in new[] { "Idle:1", "Walk:0.3", "Run:0.3", "Attack1:0.25", "Attack1:0.33", "Attack1:0.46", "Attack2:0.2", "Attack2:0.375", "Attack2:0.54", "Attack2:0.66", "Run:0.1", "Run:0.2", "Run:0.45", "Hit:0.125", "Death:1.4", "Jump:0.4", "Swim:0.3", "Swim idle:0.3", "Taunt:0.4" })
        {
            var ps = pose.Split(':');
            var clip = an.GetClip(ps[0]);
            if (clip == null) { Debug.Log("PreviewMobs: FALTA " + ps[0]); continue; }
            clip.SampleAnimation(go, float.Parse(ps[1], System.Globalization.CultureInfo.InvariantCulture));
            // Em batchmode a pele so e dobrada uma vez: assa a malha nesta pose e fotografa.
            var baked = new System.Collections.Generic.List<GameObject>();
            foreach (var smr in go.GetComponentsInChildren<SkinnedMeshRenderer>())
            {
                var m = new Mesh();
                smr.BakeMesh(m, true);
                var o = new GameObject("pose");
                o.transform.SetPositionAndRotation(smr.transform.position, smr.transform.rotation);
                o.transform.localScale = smr.transform.lossyScale;
                o.AddComponent<MeshFilter>().sharedMesh = m;
                o.AddComponent<MeshRenderer>().sharedMaterials = smr.sharedMaterials;
                baked.Add(o);
                smr.enabled = false;
            }
            Shot(cam, all.center + new Vector3(1.2f, 0.5f, 4.2f), all.center, 35f, "anim_" + ps[0].Replace(" ", "_") + "_" + ps[1] + ".png");
            foreach (var o in baked) Object.DestroyImmediate(o);
            foreach (var smr in go.GetComponentsInChildren<SkinnedMeshRenderer>()) smr.enabled = true;
        }
        an.GetClip("Idle").SampleAnimation(go, 0f);
        // Noite: lua fraca; depois com uma tocha ao lado.
        sun.intensity = 0.1f;
        sun.color = new Color(0.5f, 0.6f, 1f);
        Shader.SetGlobalVector("_BSSkyLight", new Vector4(d.x, d.y, d.z, -0.6f));
        Shot(cam, all.center + new Vector3(1.2f, 0.5f, 3.4f), all.center, 35f, "preview_noite.png");
        var torch = new GameObject("tocha").AddComponent<Light>();
        torch.type = LightType.Point;
        torch.color = new Color(1f, 0.6f, 0.25f);
        torch.intensity = 2f;
        torch.range = 6f;
        torch.renderMode = LightRenderMode.ForcePixel;
        torch.transform.position = all.center + new Vector3(1.6f, 0.4f, 1.2f);
        Shot(cam, all.center + new Vector3(1.2f, 0.5f, 3.4f), all.center, 35f, "preview_noite_tocha.png");
        torch.enabled = false;
        sun.intensity = 1f;
        sun.color = Color.white;
        Shader.SetGlobalVector("_BSSkyLight", new Vector4(d.x, d.y, d.z, 1f));
        Vector3 head = all.center + Vector3.up * 0.42f;
        Shot(cam, head + new Vector3(0.25f, 0.1f, 1.2f), head, 35f, "preview_rosto.png");
    }

    private static void Shot(Camera cam, Vector3 from, Vector3 to, float fov, string file)
    {
        cam.transform.position = from;
        cam.transform.LookAt(to);
        cam.fieldOfView = fov;
        var rt = new RenderTexture(600, 600, 24);
        cam.targetTexture = rt;
        cam.Render();
        cam.Render();
        RenderTexture.active = rt;
        var t = new Texture2D(600, 600, TextureFormat.RGB24, false);
        t.ReadPixels(new Rect(0, 0, 600, 600), 0, 0);
        t.Apply();
        File.WriteAllBytes(file, t.EncodeToPNG());
    }
}

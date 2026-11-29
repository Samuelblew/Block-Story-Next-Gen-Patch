using UnityEngine;

public sealed class TerrainBloom : MonoBehaviour
{
    private Material material;
    private Camera worldCamera;
    private bool addedDepth;
    private float indirectStrength;

    public void SetShader(Shader shader, float strength)
    {
        material = new Material(shader) { hideFlags = HideFlags.DontSave };
        worldCamera = GetComponent<Camera>();
        indirectStrength = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf)
            ? Mathf.Max(0f, strength) : 0f;
        if (indirectStrength > 0f && (worldCamera.depthTextureMode & DepthTextureMode.Depth) == 0)
        {
            worldCamera.depthTextureMode |= DepthTextureMode.Depth;
            addedDepth = true;
        }
        material.SetFloat("_IndirectStrength", indirectStrength);
    }

    private void OnRenderImage(RenderTexture source, RenderTexture destination)
    {
        if (material == null)
        {
            Graphics.Blit(source, destination);
            return;
        }

        int width = Mathf.Max(1, source.width / 4);
        int height = Mathf.Max(1, source.height / 4);
        var bright = RenderTexture.GetTemporary(width, height, 0, source.format);
        var blur = RenderTexture.GetTemporary(width, height, 0, source.format);
        RenderTexture indirect = null;
        try
        {
            bright.filterMode = FilterMode.Bilinear;
            blur.filterMode = FilterMode.Bilinear;
            Graphics.Blit(source, bright, material, 0);
            material.SetVector("_BlurAxis", new Vector4(1f / width, 0, 0, 0));
            Graphics.Blit(bright, blur, material, 1);
            material.SetVector("_BlurAxis", new Vector4(0, 1f / height, 0, 0));
            Graphics.Blit(blur, bright, material, 1);
            material.SetTexture("_BloomTex", bright);
            if (indirectStrength > 0f)
            {
                indirect = RenderTexture.GetTemporary(width, height, 0,
                    RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
                indirect.filterMode = FilterMode.Point;
                indirect.wrapMode = TextureWrapMode.Clamp;
                var projection = worldCamera.projectionMatrix;
                material.SetVector("_IndirectProjection", new Vector4(
                    Mathf.Abs(projection.m00), Mathf.Abs(projection.m11), worldCamera.farClipPlane, 0f));
                material.SetVector("_IndirectTexel", new Vector4(1f / width, 1f / height, width, height));
                Graphics.Blit(source, indirect, material, 3);
                material.SetTexture("_IndirectTex", indirect);
            }
            Graphics.Blit(source, destination, material, 2);
            material.SetTexture("_BloomTex", null);
            material.SetTexture("_IndirectTex", null);
        }
        finally
        {
            RenderTexture.ReleaseTemporary(bright);
            RenderTexture.ReleaseTemporary(blur);
            if (indirect != null)
                RenderTexture.ReleaseTemporary(indirect);
        }
    }

    private void OnDestroy()
    {
        if (addedDepth && worldCamera != null)
            worldCamera.depthTextureMode &= ~DepthTextureMode.Depth;
        if (material != null)
            Destroy(material);
    }
}


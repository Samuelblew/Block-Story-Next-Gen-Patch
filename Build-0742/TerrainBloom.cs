using UnityEngine;

public sealed class TerrainBloom : MonoBehaviour
{
    private static readonly int WaterImmersion = Shader.PropertyToID("_BSWaterImmersion");
    private static readonly int WaterSurface = Shader.PropertyToID("_BSWaterSurface");
    private static readonly int SkyLight = Shader.PropertyToID("_BSSkyLight");
    private Material material;
    private Camera worldCamera;
    private bool addedDepth;
    private bool waterEnabled;
    private RenderTextureFormat scatterFormat;
    private int skipUntilFrame;

    private void OnApplicationFocus(bool focused)
    {
        if (focused)
            skipUntilFrame = Time.frameCount + 2;
    }

    public void SetShader(Shader shader, bool waterEnabled)
    {
        material = new Material(shader) { hideFlags = HideFlags.DontSave };
        worldCamera = GetComponent<Camera>();
        bool supportsHalf = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf);
        this.waterEnabled = waterEnabled;
        scatterFormat = supportsHalf ? RenderTextureFormat.ARGBHalf : RenderTextureFormat.ARGB32;
        if ((worldCamera.depthTextureMode & DepthTextureMode.Depth) == 0)
        {
            worldCamera.depthTextureMode |= DepthTextureMode.Depth;
            addedDepth = true;
        }
    }

    public void ApplyInPlace(RenderTexture image)
    {
        if (image == null)
            return;
        var temporary = RenderTexture.GetTemporary(image.width, image.height, 0, image.format);
        try
        {
            OnRenderImage(image, temporary);
            Graphics.Blit(temporary, image);
        }
        finally
        {
            RenderTexture.ReleaseTemporary(temporary);
        }
    }

    private void OnRenderImage(RenderTexture source, RenderTexture destination)
    {
        if (material == null || !Application.isFocused || Time.frameCount < skipUntilFrame)
        {
            Graphics.Blit(source, destination);
            return;
        }

        int width = Mathf.Max(1, source.width / 4);
        int height = Mathf.Max(1, source.height / 4);
        var bright = RenderTexture.GetTemporary(width, height, 0, source.format);
        var blur = RenderTexture.GetTemporary(width, height, 0, source.format);
        RenderTexture waterScatter = null;
        RenderTexture airShafts = null;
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
            var projection = worldCamera.projectionMatrix;
            material.SetVector("_BSWaterProjection", new Vector4(
                Mathf.Abs(projection.m00), Mathf.Abs(projection.m11), worldCamera.farClipPlane, 0f));
            material.SetMatrix("_BSWaterCameraToWorld", worldCamera.cameraToWorldMatrix);
            if (waterEnabled && Shader.GetGlobalFloat(WaterImmersion) > 0.001f &&
                Shader.GetGlobalVector(WaterSurface).z > 0.5f && Shader.GetGlobalVector(SkyLight).w > 0.01f)
            {
                int scatterWidth = Mathf.Max(1, source.width / 3);
                int scatterHeight = Mathf.Max(1, source.height / 3);
                waterScatter = RenderTexture.GetTemporary(scatterWidth, scatterHeight, 0, scatterFormat, RenderTextureReadWrite.Linear);
                waterScatter.filterMode = FilterMode.Point;
                waterScatter.wrapMode = TextureWrapMode.Clamp;
                Graphics.Blit(source, waterScatter, material, 3);
                material.SetTexture("_WaterScatterTex", waterScatter);
                material.SetVector("_WaterScatterSize", new Vector4(1f / scatterWidth, 1f / scatterHeight, scatterWidth, scatterHeight));
            }
            else
                material.SetVector("_WaterScatterSize", Vector4.zero);
            Vector4 sky = Shader.GetGlobalVector(SkyLight);
            Vector3 sunDirection = new Vector3(sky.x, sky.y, sky.z);
            bool shafts = sky.w > 0.12f && sunDirection.sqrMagnitude > 0.01f &&
                Shader.GetGlobalFloat(WaterImmersion) < 0.2f;
            if (shafts)
            {
                Vector3 sunPoint = worldCamera.transform.position + sunDirection.normalized * 400f;
                Vector3 screen = worldCamera.WorldToViewportPoint(sunPoint);
                material.SetVector("_BSSunScreen", new Vector4(screen.x, screen.y, screen.z > 0f ? 1f : 0f, sky.w));
                int shaftWidth = Mathf.Max(1, source.width / 3);
                int shaftHeight = Mathf.Max(1, source.height / 3);
                airShafts = RenderTexture.GetTemporary(shaftWidth, shaftHeight, 0, source.format);
                airShafts.filterMode = FilterMode.Bilinear;
                Graphics.Blit(source, airShafts, material, 4);
                material.SetTexture("_AirShaftTex", airShafts);
                // Mais forte com o sol baixo (manha e tarde), quando os feixes aparecem.
                float low = 1f - Mathf.Clamp01((sunDirection.normalized.y - 0.15f) / 0.6f);
                material.SetFloat("_AirShaftWeight", Mathf.Lerp(0.16f, 0.32f, low) * Mathf.Clamp01(sky.w * 3f));
            }
            else
                material.SetFloat("_AirShaftWeight", 0f);
            if (airShafts == null)
                material.SetTexture("_AirShaftTex", bright);
            Graphics.Blit(source, destination, material, 2);
            material.SetTexture("_BloomTex", null);
            material.SetTexture("_WaterScatterTex", null);
            material.SetTexture("_AirShaftTex", null);
        }
        finally
        {
            RenderTexture.ReleaseTemporary(bright);
            RenderTexture.ReleaseTemporary(blur);
            if (waterScatter != null)
                RenderTexture.ReleaseTemporary(waterScatter);
            if (airShafts != null)
                RenderTexture.ReleaseTemporary(airShafts);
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




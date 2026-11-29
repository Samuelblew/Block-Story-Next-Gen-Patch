using System;
using System.Linq;
using System.Reflection;
using BepInEx;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

[BepInPlugin("blockstory.lighting.prototype", "Block Story Dynamic Lighting", "0.5.0")]
public sealed class DynamicLighting : BaseUnityPlugin
{
    private readonly TerrainLighting terrain = new TerrainLighting();
    private Light sun;
    private LightShadows originalSunShadows;
    private Light torch;
    private UniversalRenderPipelineAsset pipeline;
    private readonly System.Collections.Generic.Dictionary<FieldInfo, object> previousFields =
        new System.Collections.Generic.Dictionary<FieldInfo, object>();
    private float originalDistance;
    private bool distanceCaptured;
    private UnityEngine.ShadowQuality originalBuiltinShadows;
    private int originalPixelLights;
    private bool builtinCaptured;
    private bool sunEnabled;
    private bool torchEnabled;
    private bool reported;
    private bool cameraReported;
    private bool unsupportedReported;

    private void LateUpdate()
    {
        var keyboard = Keyboard.current;
        if (keyboard != null && keyboard.f8Key.wasPressedThisFrame)
        {
            sunEnabled = !sunEnabled;
            Logger.LogInfo("Sombras solares do mod: " + sunEnabled);
        }

        if (keyboard != null && keyboard.f9Key.wasPressedThisFrame)
        {
            torchEnabled = !torchEnabled;
            Logger.LogInfo("Lanterna do mod: " + torchEnabled);
        }

        var manager = DayTimeManager.instance;
        var currentSun = manager != null && manager.isActiveAndEnabled ? manager.sunLight : null;
        var currentPipeline = GraphicsSettings.currentRenderPipeline;
        var activePipeline = currentPipeline as UniversalRenderPipelineAsset;
        if (currentSun == null || (currentPipeline != null && activePipeline == null))
        {
            if (currentSun != null && !unsupportedReported)
            {
                unsupportedReported = true;
                Logger.LogWarning("Pipeline ativo sem suporte no prototipo: " + GraphicsSettings.currentRenderPipeline);
            }
            Restore();
            return;
        }

        if (pipeline != activePipeline || sun != currentSun)
        {
            Restore();
            pipeline = activePipeline;
            sun = currentSun;
            originalSunShadows = sun.shadows;
            if (pipeline != null)
            {
                originalDistance = pipeline.shadowDistance;
                distanceCaptured = true;
                SetPipelineField("m_AdditionalLightsRenderingMode", "PerPixel");
                SetPipelineField("m_AdditionalLightShadowsSupported", true);
            }
            else
            {
                originalDistance = QualitySettings.shadowDistance;
                originalBuiltinShadows = QualitySettings.shadows;
                originalPixelLights = QualitySettings.pixelLightCount;
                builtinCaptured = true;
            }
        }

        if (!reported)
        {
            reported = true;
            var materials = (manager.groundMaterials ?? new Material[0])
                .Concat(Resources.FindObjectsOfTypeAll<GameSettings>()
                    .SelectMany(settings => new[] { settings.terrainMaterial, settings.transparentTerrainMaterial }));
            foreach (var material in materials.Where(material => material != null).Distinct())
                Logger.LogInfo("Material: " + material.name + " / " + material.shader.name +
                    " / passes: " + string.Join(", ", Enumerable.Range(0, material.passCount).Select(material.GetPassName)));
            Logger.LogInfo("Pipeline: " + (pipeline != null ? pipeline.name : "Built-in") + " / Sol: " + sun.name);
        }

        if (pipeline != null)
        {
            SetPipelineField("m_MainLightShadowsSupported", sunEnabled || OriginalMainShadows());
            pipeline.shadowDistance = sunEnabled ? Mathf.Max(64f, originalDistance) : originalDistance;
        }
        else
        {
            QualitySettings.shadows = sunEnabled || torchEnabled ? UnityEngine.ShadowQuality.All : originalBuiltinShadows;
            QualitySettings.shadowDistance = sunEnabled || torchEnabled ? Mathf.Max(64f, originalDistance) : originalDistance;
            QualitySettings.pixelLightCount = torchEnabled ? Mathf.Max(4, originalPixelLights) : originalPixelLights;
        }
        sun.shadows = sunEnabled ? LightShadows.Hard : originalSunShadows;
        var camera = Camera.main;
        UpdateTorch(camera);
        terrain.Update(camera, torch, sunEnabled ? sun : null, message => Logger.LogInfo(message));
    }

    private bool OriginalMainShadows()
    {
        var field = FindPipelineField("m_MainLightShadowsSupported");
        return field != null && (bool)(previousFields.TryGetValue(field, out var original) ? original : field.GetValue(pipeline));
    }

    private static FieldInfo FindPipelineField(string name)
    {
        return typeof(UniversalRenderPipelineAsset).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
    }

    private void SetPipelineField(string name, object value)
    {
        var field = FindPipelineField(name);
        if (field == null)
            return;
        var target = value is string enumName ? Enum.Parse(field.FieldType, enumName) : value;
        var current = field.GetValue(pipeline);
        if (!previousFields.ContainsKey(field))
            previousFields.Add(field, current);
        if (!Equals(current, target))
            field.SetValue(pipeline, target);
    }

    private void UpdateTorch(Camera camera)
    {
        if (camera == null || !torchEnabled)
        {
            if (torch != null)
                torch.enabled = false;
            return;
        }

        if (!cameraReported)
        {
            cameraReported = true;
            Logger.LogInfo("Camera da lanterna: " + camera.name);
        }

        if (torch == null)
        {
            var source = new GameObject("Block Story - lanterna de teste");
            torch = source.AddComponent<Light>();
            torch.type = LightType.Spot;
            torch.renderMode = LightRenderMode.ForcePixel;
            torch.color = new Color(1f, 0.73f, 0.42f);
            torch.intensity = 4f;
            torch.range = 14f;
            torch.spotAngle = 76f;
            torch.innerSpotAngle = 44f;
            torch.shadows = LightShadows.Hard;
        }

        var view = camera.transform;
        torch.transform.SetPositionAndRotation(view.position + view.right * 0.18f - view.up * 0.15f, view.rotation);
        torch.enabled = true;
    }

    private void OnDisable() => Restore();

    private void Restore()
    {
        terrain.Clear();
        if (sun != null)
            sun.shadows = originalSunShadows;
        if (pipeline != null)
        {
            foreach (var setting in previousFields)
                setting.Key.SetValue(pipeline, setting.Value);
            if (distanceCaptured)
                pipeline.shadowDistance = originalDistance;
        }

        if (torch != null)
        {
            torch.enabled = false;
            Destroy(torch.gameObject);
        }

        if (builtinCaptured)
        {
            QualitySettings.shadows = originalBuiltinShadows;
            QualitySettings.shadowDistance = originalDistance;
            QualitySettings.pixelLightCount = originalPixelLights;
            builtinCaptured = false;
        }

        previousFields.Clear();
        distanceCaptured = false;
        reported = false;
        cameraReported = false;
        pipeline = null;
        sun = null;
        torch = null;
    }
}







using Blocksters.Terrain.chunk;
using UnityEngine;

internal sealed class CarriedLighting
{
    private PlayerLight equipmentSource;
    private Transform owner;
    private CharacterController body;
    private Light emitter;
    internal Light Emitter => emitter;
    private float nextLookup;
    private static readonly byte Red = InvStat.GetKey(InvStat.Identifier.RedLight, InvStat.Modifier.Added);
    private static readonly byte Green = InvStat.GetKey(InvStat.Identifier.GreenLight, InvStat.Modifier.Added);
    private static readonly byte Blue = InvStat.GetKey(InvStat.Identifier.BlueLight, InvStat.Modifier.Added);

    public Transform Update(DayTimeManager world, out Vector3 bodyPosition)
    {
        bodyPosition = Vector3.zero;
        Transform player = world != null && world.isActiveAndEnabled ? world.player : null;
        if (player == null)
        {
            Clear();
            return null;
        }

        if (owner != player)
        {
            Clear();
            owner = player;
            body = player.GetComponentInParent<CharacterController>();
        }
        Transform anchor = body != null ? body.transform : player;
        if ((equipmentSource == null || !equipmentSource.isActiveAndEnabled) &&
            Time.unscaledTime >= nextLookup)
        {
            nextLookup = Time.unscaledTime + 0.75f;
            foreach (PlayerLight candidate in Object.FindObjectsByType<PlayerLight>())
            {
                if (candidate.dayTimeManager == world && candidate.equipment != null)
                {
                    equipmentSource = candidate;
                    if (candidate.motor == world.terrainNavigator)
                        break;
                }
            }
        }

        Color emission = equipmentSource != null && equipmentSource.isActiveAndEnabled
            ? ReadEquippedEmission(equipmentSource) : Color.black;
        Vector3 position = body != null
            ? anchor.TransformPoint(body.center + Vector3.up * body.height * 0.20f)
            : anchor.position;
        bodyPosition = position;
        UpdateWorldLight(position, emission);
        return anchor;
    }

    internal static Color ReadEquippedEmission(PlayerLight source)
    {
        var equipment = source.equipment;
        if (equipment == null)
            return Color.black;
        bool submerged = source.motor != null && source.motor.block.IsLiquid;
        var result = new Color(
            equipment.ApplyStats(InvStat.Identifier.RedLight, 0f),
            equipment.ApplyStats(InvStat.Identifier.GreenLight, 0f),
            equipment.ApplyStats(InvStat.Identifier.BlueLight, 0f));

        if (submerged)
        {
            result -= ItemStats(FindEquipped(equipment, "Hand Torch"));
            result -= ItemStats(FindEquipped(equipment, "Wall Torch"));
            result -= ItemStats(FindEquipped(equipment, "Candle"));
        }
        else
        {
            result -= ItemStats(FindEquipped(equipment, "Trident"));
        }

        result += ItemStats(FindEquipped(equipment, "Miner Helmet")) *
            Mathf.Max(0f, source.minerHelmetLightMultiplier - 1f);
        InvGameItem left = equipment.leftHand != null ? equipment.leftHand.item : null;
        InvGameItem right = equipment.rightHand != null ? equipment.rightHand.item : null;
        result += UnrepresentedBlockEmission(left, submerged);
        if (left != right)
            result += UnrepresentedBlockEmission(right, submerged);
        return new Color(Mathf.Max(0f, result.r), Mathf.Max(0f, result.g), Mathf.Max(0f, result.b))
            * Mathf.Max(0f, source.intensity);
    }

    private static InvGameItem FindEquipped(InvEquipment equipment, string name)
    {
        var definition = InvDatabase.FindByName(name);
        var item = definition != null ? equipment.GetItem(definition.slot) : null;
        return item != null && item.baseItem == definition ? item : null;
    }

    private static Color ItemStats(InvGameItem item)
    {
        if (item == null || item.stats == null)
            return Color.black;
        item.stats.TryGetValue(Red, out float r);
        item.stats.TryGetValue(Green, out float g);
        item.stats.TryGetValue(Blue, out float b);
        return new Color(r, g, b);
    }

    private static Color UnrepresentedBlockEmission(InvGameItem item, bool submerged)
    {
        if (item == null || item.baseItem == null || ItemStats(item).maxColorComponent > 0f)
            return Color.black;
        string name = item.baseItem.name;
        if (submerged && (name == "Hand Torch" || name == "Wall Torch" || name == "Candle"))
            return Color.black;
        Block block = BlockItemData.ToBlock(item);
        if (block.type == null || block.type.air)
            return Color.black;
        BlockLight light = block.type.getLight(block);
        return new Color(light.R / 15f, light.G / 15f, light.B / 15f);
    }

    private void UpdateWorldLight(Vector3 position, Color emission)
    {
        float peak = emission.maxColorComponent;
        if (emitter == null)
        {
            if (peak <= 0.001f)
                return;
            emitter = new GameObject("Block Story - luz do equipamento").AddComponent<Light>();
            emitter.type = LightType.Point;
            emitter.renderMode = LightRenderMode.ForcePixel;
            emitter.shadows = LightShadows.Soft;
            emitter.shadowNearPlane = 0.15f;
            emitter.shadowCustomResolution = 512;
            emitter.range = 11f;
            emitter.intensity = 0f;
            emitter.color = emission / peak;
        }

        emitter.transform.position = position;
        float blend = 1f - Mathf.Exp(-16f * Time.unscaledDeltaTime);
        if (peak > 0.001f)
            emitter.color = Color.Lerp(emitter.color, emission / peak, blend);
        emitter.intensity = Mathf.Lerp(emitter.intensity, Mathf.Min(2.4f, peak * 1.1f), blend);
        emitter.enabled = emitter.intensity > 0.001f;
    }

    public void Clear()
    {
        equipmentSource = null;
        owner = null;
        body = null;
        nextLookup = 0f;
        if (emitter != null)
        {
            emitter.enabled = false;
            Object.Destroy(emitter.gameObject);
            emitter = null;
        }
    }
}


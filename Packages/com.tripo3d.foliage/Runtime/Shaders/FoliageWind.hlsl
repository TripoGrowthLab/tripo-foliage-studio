#ifndef TRIPO_FOLIAGE_WIND_INCLUDED
#define TRIPO_FOLIAGE_WIND_INCLUDED

// Shared World-Space Wind displacement used across UniversalForward, ShadowCaster, DepthOnly, and DepthNormals.
// Anti-tear contract:
// - vertexColor.r : Primary bend weight (0 at root -> 1 at tip; for mounted 3D flower head equals stem tip weight)
// - vertexColor.g : High-frequency edge/petal flutter weight (0 at calyx -> ramps outward)
// - vertexColor.b : Deterministic per-blade/per-plant phase offset
// - vertexColor.a : Baked ground AO
// - uv1.x         : Stem tip local Y height (for mounted 3D flower head)
// - uv1.y         : 1.0 if mounted 3D flower head, 0.0 for leaves/stem

float3 ApplyTripoFoliageWindWS(
    float3 positionWS,
    float3 pivotWS,
    float4 vertexColor,
    float2 uv1,
    float3 windDirectionWS,
    float windStrength,
    float windSpeed,
    float gustScale,
    float flutterStrength)
{
    float3 dir = normalize(float3(windDirectionWS.x, 0.0, windDirectionWS.z) + float3(1e-5, 0.0, 0.0));
    float3 perp = float3(-dir.z, 0.0, dir.x);

    float phase = vertexColor.b * 6.2831853;
    float isMountedHead = step(0.5, uv1.y);

    // Mounted 3D flower head samples primary gust wave at the plant's stem pivot so head & stem tip share exact rigid motion
    float2 sampleXZ = lerp(positionWS.xz, pivotWS.xz, isMountedHead);
    float waveArg = dot(sampleXZ, dir.xz) * gustScale + _Time.y * windSpeed + phase;
    float gust = sin(waveArg) * 0.65 + sin(waveArg * 2.13 + 1.3) * 0.35;

    // Primary wind bend (always anchored to 0 at root because vertexColor.r == 0 at root)
    float bend = vertexColor.r * windStrength * (0.45 + 0.55 * gust);
    float3 disp = dir * bend;
    // Slight arc drop so bending preserves stem/blade length visually
    disp.y -= abs(bend) * 0.22 * vertexColor.r;

    // High-frequency flutter (ramps smoothly from 0 at calyx on mounted heads so base never tears)
    float flutterWave = sin(_Time.y * (windSpeed * 3.7) + dot(positionWS.xz, float2(7.3, 5.1)) + phase * 2.0);
    disp += perp * (flutterWave * vertexColor.g * flutterStrength * windStrength);

    return positionWS + disp;
}

#endif

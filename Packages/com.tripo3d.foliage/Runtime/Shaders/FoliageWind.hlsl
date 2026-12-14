#ifndef TRIPO_FOLIAGE_WIND_INCLUDED
#define TRIPO_FOLIAGE_WIND_INCLUDED

// Optional global time override (> 0) for deterministic offline 30fps video capture; defaults to _Time.y
float _TripoWindTimeOverride;

float GetTripoWindTime()
{
    return _TripoWindTimeOverride > 0.0001 ? _TripoWindTimeOverride : _Time.y;
}

// Shared World-Space Wind displacement used across UniversalForward, ShadowCaster, DepthOnly, and DepthNormals.
// Outputs both displaced world position and normalized gust factor (0..1) for sunlit wind-wave highlight sheen.
void ApplyTripoFoliageWindWS(
    float3 positionWS,
    float3 pivotWS,
    float4 vertexColor,
    float2 uv1,
    float3 windDirectionWS,
    float windStrength,
    float windSpeed,
    float gustScale,
    float flutterStrength,
    out float3 outPosWS,
    out float outGustFactor)
{
    float t = GetTripoWindTime();
    float3 dir = normalize(float3(windDirectionWS.x, 0.0, windDirectionWS.z) + float3(1e-5, 0.0, 0.0));
    float3 perp = float3(-dir.z, 0.0, dir.x);

    float phase = vertexColor.b * 6.2831853;
    float isMountedHead = step(0.5, uv1.y);

    // Mounted 3D flower head samples primary gust wave at the plant's stem pivot so head & stem tip share exact rigid motion
    float2 sampleXZ = lerp(positionWS.xz, pivotWS.xz, isMountedHead);

    // Dual-frequency rolling meadow wind wave (broad rolling gust + medium ripple)
    float broadArg = dot(sampleXZ, dir.xz) * (gustScale * 0.45) - t * (windSpeed * 0.75);
    float fineArg  = dot(sampleXZ, dir.xz) * gustScale - t * windSpeed + phase;
    float gustWave = (sin(broadArg) * 0.5 + 0.5) * 0.65 + (sin(fineArg) * 0.5 + 0.5) * 0.35;
    outGustFactor = saturate(gustWave);

    // Primary wind bend (always strictly 0 at root because vertexColor.r == 0 at root)
    float bend = vertexColor.r * windStrength * (0.25 + 0.95 * gustWave);
    float3 disp = dir * bend;
    disp.y -= abs(bend) * 0.24 * vertexColor.r;

    // High-frequency edge/petal flutter (ramps smoothly from 0 at calyx on mounted heads so base never tears)
    float flutterWave = sin(t * (windSpeed * 3.4) + dot(positionWS.xz, float2(6.7, 4.9)) + phase * 2.0);
    disp += perp * (flutterWave * vertexColor.g * flutterStrength * windStrength);

    outPosWS = positionWS + disp;
}

#endif

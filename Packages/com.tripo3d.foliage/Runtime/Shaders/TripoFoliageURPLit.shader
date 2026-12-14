Shader "TripoFoliage/URP Foliage Lit"
{
    Properties
    {
        _BaseMap ("Shared Atlas BaseMap", 2D) = "white" {}
        [Normal] _BumpMap ("Shared Atlas NormalMap", 2D) = "bump" {}
        _BumpScale ("Normal Map Strength", Range(0.0, 2.0)) = 0.85
        _BaseColor ("Tint Color", Color) = (1, 1, 1, 1)
        _Cutoff ("Alpha Clip Threshold", Range(0.05, 0.95)) = 0.42
        _Smoothness ("Smoothness", Range(0.0, 1.0)) = 0.22

        [Header(Stylized Meadow Shading)]
        _BacklightStrength ("Backlight Subsurface Strength", Range(0.0, 2.0)) = 0.72
        _BacklightTint ("Backlight Subsurface Tint", Color) = (0.98, 0.96, 0.55, 1)
        _WrapLighting ("Diffuse Wrap Softness", Range(0.0, 0.6)) = 0.32
        _AoStrength ("Vertex Ground AO Strength", Range(0.0, 1.0)) = 0.70
        _GroundBlendColor ("Root Ground Blend Color", Color) = (0.28, 0.38, 0.16, 1)
        _GroundBlendStrength ("Root Ground Blend Strength", Range(0.0, 0.8)) = 0.38
        _BiomeWarmTint ("Meadow Warm Patch Tint", Color) = (1.10, 1.04, 0.84, 1)
        _BiomeCoolTint ("Meadow Cool Patch Tint", Color) = (0.86, 0.98, 0.92, 1)
        _BiomeNoiseScale ("Biome Patch Scale", Range(0.02, 0.5)) = 0.11
        _WindSheenStrength ("Sunlit Wind Wave Sheen", Range(0.0, 0.6)) = 0.16

        [Header(World Space Wind)]
        _WindDirection ("Wind Direction (XZ)", Vector) = (1.0, 0.0, 0.35, 0.0)
        _WindStrength ("Wind Strength", Range(0.0, 1.0)) = 0.16
        _WindSpeed ("Wind Speed", Range(0.0, 8.0)) = 1.9
        _WindGustScale ("Wind Gust Spatial Scale", Range(0.05, 2.0)) = 0.32
        _FlutterStrength ("Edge Flutter Strength", Range(0.0, 0.5)) = 0.14
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "TransparentCutout"
            "Queue" = "AlphaTest"
        }

        Cull Off

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "FoliageWind.hlsl"

        TEXTURE2D(_BaseMap);
        SAMPLER(sampler_BaseMap);
        TEXTURE2D(_BumpMap);
        SAMPLER(sampler_BumpMap);

        CBUFFER_START(UnityPerMaterial)
            float4 _BaseMap_ST;
            half _BumpScale;
            half4 _BaseColor;
            half _Cutoff;
            half _Smoothness;
            half _BacklightStrength;
            half4 _BacklightTint;
            half _WrapLighting;
            half _AoStrength;
            half4 _GroundBlendColor;
            half _GroundBlendStrength;
            half4 _BiomeWarmTint;
            half4 _BiomeCoolTint;
            float _BiomeNoiseScale;
            half _WindSheenStrength;
            float4 _WindDirection;
            float _WindStrength;
            float _WindSpeed;
            float _WindGustScale;
            float _FlutterStrength;
        CBUFFER_END

        half EvalBiomePatch01(float2 xz, float scale)
        {
            float2 p = xz * scale;
            float n = sin(p.x * 1.13 + sin(p.y * 0.71)) * 0.5 + 0.5;
            float n2 = cos(p.y * 1.37 - sin(p.x * 0.89)) * 0.5 + 0.5;
            return (half)saturate(n * 0.6 + n2 * 0.4);
        }
        ENDHLSL

        // =========================================================================
        // Pass 1: UniversalForward (Stylized Meadow PBR + Biome Variation + Wind Sheen)
        // =========================================================================
        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }

            HLSLPROGRAM
            #pragma vertex VertForward
            #pragma fragment FragForward
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX _ADDITIONAL_LIGHTS
            #pragma multi_compile_fragment _ _SHADOWS_SOFT
            #pragma multi_compile_fog
            #pragma multi_compile_instancing

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float4 tangentOS  : TANGENT;
                float2 uv0        : TEXCOORD0;
                float2 uv1        : TEXCOORD1;
                float4 color      : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
                float3 positionWS : TEXCOORD1;
                float3 normalWS   : TEXCOORD2;
                half4  foliageData : TEXCOORD3; // x=groundAO, y=windWeight, z=gustFactor, w=isMountedHead
                float  fogFactor  : TEXCOORD4;
                half4  tangentWS  : TEXCOORD5;  // xyz=tangentWS, w=sign
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            Varyings VertForward(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, output);

                float3 pivotWS = TransformObjectToWorld(float3(0, 0, 0));
                float3 posWS = TransformObjectToWorld(input.positionOS.xyz);
                float gustFactor;
                ApplyTripoFoliageWindWS(
                    posWS, pivotWS, input.color, input.uv1,
                    _WindDirection.xyz, _WindStrength, _WindSpeed, _WindGustScale, _FlutterStrength,
                    posWS, gustFactor);

                output.positionWS = posWS;
                output.positionCS = TransformWorldToHClip(posWS);
                output.normalWS = TransformObjectToWorldNormal(input.normalOS);
                half3 tanWS = (half3)TransformObjectToWorldDir(input.tangentOS.xyz);
                half tanSign = (half)(input.tangentOS.w * GetOddNegativeScale());
                output.tangentWS = half4(tanWS, tanSign);
                output.uv = TRANSFORM_TEX(input.uv0, _BaseMap);
                output.foliageData = half4(
                    (half)input.color.a,
                    (half)input.color.r,
                    (half)gustFactor,
                    (half)step(0.5, input.uv1.y));
                output.fogFactor = ComputeFogFactor(output.positionCS.z);
                return output;
            }

            half4 FragForward(Varyings input, FRONT_FACE_TYPE cullFace : FRONT_FACE_SEMANTIC) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);

                half4 tex = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv) * _BaseColor;
                clip(tex.a - _Cutoff);

                half rawAO = input.foliageData.x;
                half windW = input.foliageData.y;
                half gust = input.foliageData.z;
                half isHead = input.foliageData.w;

                // Subtle world-space biome patch tint (stronger on leaves/grass, gentler on vibrant petals)
                half patch01 = EvalBiomePatch01(input.positionWS.xz, _BiomeNoiseScale);
                half3 biomeTint = lerp(_BiomeCoolTint.rgb, _BiomeWarmTint.rgb, patch01);
                half3 albedo = tex.rgb * lerp(biomeTint, half3(1, 1, 1), isHead * 0.65h);

                // Root-to-ground soft color blending so foliage feels organically rooted in soil/grass
                half rootBlend = saturate(1.0h - (rawAO - 0.42h) * 2.6h) * _GroundBlendStrength * (1.0h - isHead);
                albedo = lerp(albedo, _GroundBlendColor.rgb, rootBlend);

                float3 geomNormalWS = normalize(input.normalWS);
                float3 tangentWS = normalize((float3)input.tangentWS.xyz);
                // Re-orthogonalize tangent against interpolated fluffy normal so TBN frame stays strictly orthonormal
                tangentWS = normalize(tangentWS - geomNormalWS * dot(geomNormalWS, tangentWS));
                float3 bitangentWS = cross(geomNormalWS, tangentWS) * (float)input.tangentWS.w;
                half3 normalTS = UnpackNormalScale(SAMPLE_TEXTURE2D(_BumpMap, sampler_BumpMap, input.uv), _BumpScale);
                float3 normalWS = normalize(TransformTangentToWorld(normalTS, half3x3((half3)tangentWS, (half3)bitangentWS, (half3)geomNormalWS)));
                normalWS = IS_FRONT_VFACE(cullFace, normalWS, -normalWS);

                float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                Light mainLight = GetMainLight(shadowCoord);

                // Soft wrapped diffuse lighting (Ghibli / Zelda foliage softness)
                half NdotL = dot(normalWS, mainLight.direction);
                half wrappedDiffuse = saturate((NdotL + _WrapLighting) / (1.0h + _WrapLighting));

                half3 viewDirWS = normalize(GetWorldSpaceViewDir(input.positionWS));
                half backLight = saturate(dot(-mainLight.direction, viewDirWS));
                half tipTranslucency = lerp(0.35h, 1.0h, windW);
                half3 transmission = (pow(backLight, 2.5h) * 0.75h + saturate(-NdotL) * 0.25h)
                    * _BacklightStrength * tipTranslucency * _BacklightTint.rgb
                    * mainLight.color * mainLight.shadowAttenuation;

                // Sunlit rolling wind-wave highlight across tips of meadow grass
                half waveSheen = gust * windW * _WindSheenStrength * mainLight.shadowAttenuation * (1.0h - isHead * 0.5h);

                half ao = lerp(1.0h, rawAO, _AoStrength);
                half3 ambient = SampleSH(normalWS) * ao;
                half3 direct = mainLight.color * (wrappedDiffuse * mainLight.shadowAttenuation * mainLight.distanceAttenuation);

                float3 halfVec = normalize(mainLight.direction + viewDirWS);
                half spec = pow(saturate(dot(normalWS, halfVec)), 28.0h) * _Smoothness * 0.28h * mainLight.shadowAttenuation;

                half3 color = albedo * (ambient + direct) + albedo * transmission + (mainLight.color * (spec + waveSheen));
                color = MixFog(color, input.fogFactor);
                return half4(color, 1.0h);
            }
            ENDHLSL
        }

        // =========================================================================
        // Pass 2: ShadowCaster (Synced World-Space Wind)
        // =========================================================================
        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }

            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull Off

            HLSLPROGRAM
            #pragma vertex VertShadow
            #pragma fragment FragShadow
            #pragma multi_compile_instancing
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"

            float3 _LightDirection;
            float3 _LightPosition;

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float2 uv0        : TEXCOORD0;
                float2 uv1        : TEXCOORD1;
                float4 color      : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            Varyings VertShadow(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, output);

                float3 pivotWS = TransformObjectToWorld(float3(0, 0, 0));
                float3 posWS = TransformObjectToWorld(input.positionOS.xyz);
                float unusedGust;
                ApplyTripoFoliageWindWS(
                    posWS, pivotWS, input.color, input.uv1,
                    _WindDirection.xyz, _WindStrength, _WindSpeed, _WindGustScale, _FlutterStrength,
                    posWS, unusedGust);

                float3 normalWS = TransformObjectToWorldNormal(input.normalOS);
                #if _CASTING_PUNCTUAL_LIGHT_SHADOW
                    float3 lightDirWS = normalize(_LightPosition - posWS);
                #else
                    float3 lightDirWS = _LightDirection;
                #endif

                float4 posCS = TransformWorldToHClip(ApplyShadowBias(posWS, normalWS, lightDirWS));
                #if UNITY_REVERSED_Z
                    posCS.z = min(posCS.z, UNITY_NEAR_CLIP_VALUE);
                #else
                    posCS.z = max(posCS.z, UNITY_NEAR_CLIP_VALUE);
                #endif

                output.positionCS = posCS;
                output.uv = TRANSFORM_TEX(input.uv0, _BaseMap);
                return output;
            }

            half4 FragShadow(Varyings input) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                half alpha = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv).a * _BaseColor.a;
                clip(alpha - _Cutoff);
                return 0;
            }
            ENDHLSL
        }

        // =========================================================================
        // Pass 3: DepthOnly (Synced World-Space Wind)
        // =========================================================================
        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }

            ZWrite On
            ColorMask R
            Cull Off

            HLSLPROGRAM
            #pragma vertex VertDepth
            #pragma fragment FragDepth
            #pragma multi_compile_instancing

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv0        : TEXCOORD0;
                float2 uv1        : TEXCOORD1;
                float4 color      : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            Varyings VertDepth(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, output);

                float3 pivotWS = TransformObjectToWorld(float3(0, 0, 0));
                float3 posWS = TransformObjectToWorld(input.positionOS.xyz);
                float unusedGust;
                ApplyTripoFoliageWindWS(
                    posWS, pivotWS, input.color, input.uv1,
                    _WindDirection.xyz, _WindStrength, _WindSpeed, _WindGustScale, _FlutterStrength,
                    posWS, unusedGust);

                output.positionCS = TransformWorldToHClip(posWS);
                output.uv = TRANSFORM_TEX(input.uv0, _BaseMap);
                return output;
            }

            half FragDepth(Varyings input) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                half alpha = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv).a * _BaseColor.a;
                clip(alpha - _Cutoff);
                return 0;
            }
            ENDHLSL
        }

        // =========================================================================
        // Pass 4: DepthNormals (Synced World-Space Wind + VFACE)
        // =========================================================================
        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }

            ZWrite On
            Cull Off

            HLSLPROGRAM
            #pragma vertex VertDepthNormals
            #pragma fragment FragDepthNormals
            #pragma multi_compile_instancing

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float2 uv0        : TEXCOORD0;
                float2 uv1        : TEXCOORD1;
                float4 color      : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
                float3 normalWS   : TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            Varyings VertDepthNormals(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, output);

                float3 pivotWS = TransformObjectToWorld(float3(0, 0, 0));
                float3 posWS = TransformObjectToWorld(input.positionOS.xyz);
                float unusedGust;
                ApplyTripoFoliageWindWS(
                    posWS, pivotWS, input.color, input.uv1,
                    _WindDirection.xyz, _WindStrength, _WindSpeed, _WindGustScale, _FlutterStrength,
                    posWS, unusedGust);

                output.positionCS = TransformWorldToHClip(posWS);
                output.normalWS = TransformObjectToWorldNormal(input.normalOS);
                output.uv = TRANSFORM_TEX(input.uv0, _BaseMap);
                return output;
            }

            half4 FragDepthNormals(Varyings input, FRONT_FACE_TYPE cullFace : FRONT_FACE_SEMANTIC) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                half alpha = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv).a * _BaseColor.a;
                clip(alpha - _Cutoff);

                float3 n = normalize(input.normalWS);
                n = IS_FRONT_VFACE(cullFace, n, -n);
                return half4(NormalizeNormalPerPixel(n), 0.0h);
            }
            ENDHLSL
        }
    }
}

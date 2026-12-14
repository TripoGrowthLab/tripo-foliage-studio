Shader "TripoFoliage/URP Foliage Lit"
{
    Properties
    {
        _BaseMap ("Shared Atlas BaseMap", 2D) = "white" {}
        _BaseColor ("Tint Color", Color) = (1, 1, 1, 1)
        _Cutoff ("Alpha Clip Threshold", Range(0.05, 0.95)) = 0.45
        _Smoothness ("Smoothness", Range(0.0, 1.0)) = 0.18
        _BacklightStrength ("Backlight Wrap Strength", Range(0.0, 1.5)) = 0.45
        _BacklightTint ("Backlight Tint", Color) = (0.85, 0.95, 0.55, 1)
        _AoStrength ("Vertex Ground AO Strength", Range(0.0, 1.0)) = 0.75

        [Header(World Space Wind)]
        _WindDirection ("Wind Direction (XZ)", Vector) = (1.0, 0.0, 0.35, 0.0)
        _WindStrength ("Wind Strength", Range(0.0, 1.0)) = 0.14
        _WindSpeed ("Wind Speed", Range(0.0, 8.0)) = 1.8
        _WindGustScale ("Wind Gust Spatial Scale", Range(0.05, 2.0)) = 0.35
        _FlutterStrength ("Edge Flutter Strength", Range(0.0, 0.5)) = 0.12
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

        CBUFFER_START(UnityPerMaterial)
            float4 _BaseMap_ST;
            half4 _BaseColor;
            half _Cutoff;
            half _Smoothness;
            half _BacklightStrength;
            half4 _BacklightTint;
            half _AoStrength;
            float4 _WindDirection;
            float _WindStrength;
            float _WindSpeed;
            float _WindGustScale;
            float _FlutterStrength;
        CBUFFER_END
        ENDHLSL

        // =========================================================================
        // Pass 1: UniversalForward (PBR + Double-Sided VFACE + Backlight Wrap + AO)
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
                half   groundAO   : TEXCOORD3;
                float  fogFactor  : TEXCOORD4;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            Varyings VertForward(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, output);

                float3 pivotWS = TransformObjectToWorld(float3(0, 0, 0));
                float3 posWS = TransformObjectToWorld(input.positionOS.xyz);
                posWS = ApplyTripoFoliageWindWS(
                    posWS, pivotWS, input.color, input.uv1,
                    _WindDirection.xyz, _WindStrength, _WindSpeed, _WindGustScale, _FlutterStrength);

                output.positionWS = posWS;
                output.positionCS = TransformWorldToHClip(posWS);
                output.normalWS = TransformObjectToWorldNormal(input.normalOS);
                output.uv = TRANSFORM_TEX(input.uv0, _BaseMap);
                output.groundAO = lerp(1.0h, (half)input.color.a, _AoStrength);
                output.fogFactor = ComputeFogFactor(output.positionCS.z);
                return output;
            }

            half4 FragForward(Varyings input, FRONT_FACE_TYPE cullFace : FRONT_FACE_SEMANTIC) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);

                half4 tex = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv) * _BaseColor;
                clip(tex.a - _Cutoff);

                float3 normalWS = normalize(input.normalWS);
                normalWS = IS_FRONT_VFACE(cullFace, normalWS, -normalWS);

                float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                Light mainLight = GetMainLight(shadowCoord);

                half NdotL = saturate(dot(normalWS, mainLight.direction));
                half3 viewDirWS = normalize(GetWorldSpaceViewDir(input.positionWS));

                // Subsurface backlight wrap transmission when viewing foliage against sun
                half backLight = saturate(dot(-mainLight.direction, viewDirWS));
                half3 transmission = pow(backLight, 3.0h) * _BacklightStrength * _BacklightTint.rgb * mainLight.color * mainLight.shadowAttenuation;

                half3 ambient = SampleSH(normalWS) * input.groundAO;
                half3 direct = mainLight.color * (NdotL * mainLight.shadowAttenuation * mainLight.distanceAttenuation);

                // Simple subtle specular sheen
                float3 halfVec = normalize(mainLight.direction + viewDirWS);
                half spec = pow(saturate(dot(normalWS, halfVec)), 24.0h) * _Smoothness * 0.25h * mainLight.shadowAttenuation;

                half3 color = tex.rgb * (ambient + direct) + tex.rgb * transmission + mainLight.color * spec;
                color = MixFog(color, input.fogFactor);
                return half4(color, 1.0h);
            }
            ENDHLSL
        }

        // =========================================================================
        // Pass 2: ShadowCaster (Identical World-Space Wind so shadows sway in sync)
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
                posWS = ApplyTripoFoliageWindWS(
                    posWS, pivotWS, input.color, input.uv1,
                    _WindDirection.xyz, _WindStrength, _WindSpeed, _WindGustScale, _FlutterStrength);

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
        // Pass 3: DepthOnly (Synced wind for URP depth prepass / DOF)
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
                posWS = ApplyTripoFoliageWindWS(
                    posWS, pivotWS, input.color, input.uv1,
                    _WindDirection.xyz, _WindStrength, _WindSpeed, _WindGustScale, _FlutterStrength);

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
        // Pass 4: DepthNormals (Synced wind + VFACE normal flip for Unity 6 SSAO/Forward+)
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
                posWS = ApplyTripoFoliageWindWS(
                    posWS, pivotWS, input.color, input.uv1,
                    _WindDirection.xyz, _WindStrength, _WindSpeed, _WindGustScale, _FlutterStrength);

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

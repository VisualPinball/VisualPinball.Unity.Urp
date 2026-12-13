// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
// Licensed under the GNU General Public License v3 or later.

// Keep URP Lit's front lighting, including the full deferred light list. Back-lighting
// goes into the emission term before either pipeline pass applies exposure.
Shader "Hidden/VPE/URP/Translucent"
{
	Properties
	{
		[MainTexture] _BaseMap("Albedo", 2D) = "white" {}
		[MainColor] _BaseColor("Color", Color) = (1,1,1,1)
		_Cutoff("Alpha Cutoff", Range(0,1)) = 0.5
		_Smoothness("Smoothness", Range(0,1)) = 0.5
		_Metallic("Metallic", Range(0,1)) = 0
		_MetallicGlossMap("Metallic", 2D) = "white" {}
		_BumpScale("Scale", Float) = 1
		_BumpMap("Normal Map", 2D) = "bump" {}
		_OcclusionStrength("Strength", Range(0,1)) = 1
		_OcclusionMap("Occlusion", 2D) = "white" {}
		[HDR] _EmissionColor("Color", Color) = (0,0,0)
		_EmissionMap("Emission", 2D) = "white" {}
		[NoScaleOffset] _ThicknessMap("Thickness", 2D) = "white" {}
		_SpecColor("Thickness Min, Max, Transmission Mask", Vector) = (0,0,1,0)
		[HideInInspector] _Surface("__surface", Float) = 0
		[HideInInspector] _Cull("__cull", Float) = 2
		[HideInInspector] _AlphaClip("__clip", Float) = 0
		[HideInInspector] _SrcBlend("__src", Float) = 1
		[HideInInspector] _DstBlend("__dst", Float) = 0
		[HideInInspector] _ZWrite("__zw", Float) = 1
		[HideInInspector] _AlphaToMask("__alphaToMask", Float) = 0
		[HideInInspector] _AddPrecomputedVelocity("_AddPrecomputedVelocity", Float) = 0
	}

	SubShader
	{
		Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "UniversalMaterialType"="Lit" }
		Cull [_Cull]
		ZWrite On

		HLSLINCLUDE
		#pragma shader_feature_local _NORMALMAP
		#pragma shader_feature_local_fragment _ALPHATEST_ON
		#pragma shader_feature_local_fragment _EMISSION
		#pragma shader_feature_local_fragment _METALLICSPECGLOSSMAP
		#pragma shader_feature_local_fragment _OCCLUSIONMAP

		#pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
		#pragma multi_compile _ _LIGHT_FALLOFF_QUADRATIC
		#pragma multi_compile _ EVALUATE_SH_MIXED EVALUATE_SH_VERTEX
		#pragma multi_compile _ _LIGHT_LAYERS
		#pragma multi_compile_fragment _ _CLUSTER_LIGHT_LOOP
		#pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
		#pragma multi_compile_fragment _ _REFLECTION_PROBE_BLENDING
		#pragma multi_compile_fragment _ _REFLECTION_PROBE_BOX_PROJECTION
		#pragma multi_compile_fragment _ _REFLECTION_PROBE_ATLAS
		#pragma multi_compile_fragment _ _SCREEN_SPACE_REFLECTION
		#pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
		#pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
		#pragma multi_compile_fragment _ _SCREEN_SPACE_IRRADIANCE
		#pragma multi_compile_fragment _ _LIGHT_COOKIES
		#pragma multi_compile _ _EXPOSURE
		#pragma multi_compile_fragment _ _DBUFFER_MRT1 _DBUFFER_MRT2 _DBUFFER_MRT3
		#pragma multi_compile _ LIGHTMAP_SHADOW_MIXING
		#pragma multi_compile _ SHADOWS_SHADOWMASK
		#pragma multi_compile _ DIRLIGHTMAP_COMBINED
		#pragma multi_compile _ LIGHTMAP_ON
		#pragma multi_compile _ DYNAMICLIGHTMAP_ON
		#pragma multi_compile_fragment _ LIGHTMAP_BICUBIC_SAMPLING
		#pragma multi_compile _ USE_LEGACY_LIGHTMAPS
		#pragma multi_compile _ LOD_FADE_CROSSFADE
		#pragma multi_compile_instancing
		#pragma instancing_options renderinglayer
		#include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/RenderingLayers.hlsl"
		#include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Fog.hlsl"
		#include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DOTS.hlsl"

		#include "Packages/com.unity.render-pipelines.universal/Shaders/LitInput.hlsl"
		#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

		TEXTURE2D(_ThicknessMap);
		SAMPLER(sampler_ThicknessMap);
		float4 _VpeTransmissionLights; // x: additional light count, y: any Forward culling masks
		float4 _VpeExcludedLayers[(MAX_VISIBLE_LIGHTS + 3) / 4];

		uint ExcludedLayers(uint index)
		{
			return asuint(_VpeExcludedLayers[index / 4][index % 4]);
		}

		float3 TransmittedLight(float3 positionWS, half3 normalWS, float4 positionCS, float2 uv, half4 shadowMask)
		{
			float3 irradiance = 0;
		#if USE_CLUSTER_LIGHT_LOOP
			InputData inputData = (InputData)0;
			inputData.positionWS = positionWS;
			inputData.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(positionCS);
		#endif
			normalWS = normalize(normalWS);
			uint layers = GetMeshRenderingLayer();
			// URP does not expose the GameObject layer in a shader. Every light
			// selected for this object rules out the layers its mask excludes.
			// This admits all lamps sharing an allowed mask, even beyond the list.
			uint possibleLayers = ~0u;
			[branch] if (_VpeTransmissionLights.y != 0) {
				for (int i = 0; i < GetAdditionalLightsCount(); i++)
					possibleLayers &= ~ExcludedLayers(GetPerObjectLightIndex(i));
			}
			// Clustered URP supplies per-pixel indices. Otherwise use URP's full buffer:
			// a lamp directly under a long plastic can miss the per-object shortlist.
			uint count = min((uint)_VpeTransmissionLights.x, (uint)MAX_VISIBLE_LIGHTS);
			LIGHT_LOOP_BEGIN(count)
				float4 position = _AdditionalLightsPosition[lightIndex];
				float3 toLamp = position.xyz - positionWS;
				// Reject directional, front-facing and out-of-range lights before shadow sampling.
				if (position.w == 0 || dot(toLamp, normalWS) >= 0 ||
					dot(toLamp, toLamp) * _AdditionalLightsAttenuation[lightIndex].x >= 1) continue;
				[branch] if (_VpeTransmissionLights.y != 0) {
					if ((possibleLayers & ExcludedLayers(lightIndex)) != 0) continue;
				}

				Light lamp = GetAdditionalPerObjectLight(lightIndex, positionWS);
				if (!IsMatchingLightLayer(lamp, layers)) continue;
				half shadow = AdditionalLightShadow(lightIndex, positionWS, lamp.direction,
					shadowMask, _AdditionalLightsOcclusionProbes[lightIndex], true);
				half3 color = lamp.color * SampleAdditionalLightCookie(lightIndex, positionWS);
				half back = saturate(-dot(normalWS, lamp.direction));
				irradiance += color * (lamp.distanceAttenuation * shadow * back);
			LIGHT_LOOP_END
			// Approximate the HDRP plastic profiles: a thin print passes 60% of the
			// incident light, falling by three stops across the thickness range.
			half sampleValue = SAMPLE_TEXTURE2D(_ThicknessMap, sampler_ThicknessMap, uv).r;
			half thickness = lerp(_SpecColor.x, _SpecColor.y, sampleValue);
			return irradiance * (0.6 * _SpecColor.z * exp2(-3.0 * thickness));
		}

		// Both Lit passes initialize their surface from UV alone. Supply the fragment's
		// position and geometric normal here so scratches don't steer transmitted light.
		#define InitializeStandardLitSurfaceData(uv0, surface) \
			InitializeStandardLitSurfaceData(uv0, surface); \
			surface.metallic = 0; \
			half4 receiverMask = SAMPLE_SHADOWMASK(input.staticLightmapUV); \
			surface.emission += surface.albedo * TransmittedLight(input.positionWS, input.normalWS, input.positionCS, uv0, receiverMask)
		ENDHLSL

		Pass
		{
			Name "ForwardLit"
			Tags { "LightMode"="UniversalForward" }
			AlphaToMask [_AlphaToMask]
			HLSLPROGRAM
			#pragma target 3.5
			#pragma vertex LitPassVertex
			#pragma fragment LitPassFragment
			#pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX
			#pragma multi_compile_fragment _ _ADDITIONAL_LIGHTS
			#pragma multi_compile_fragment _ _VOLUMETRIC_FOG
			#pragma multi_compile_fragment _FOG_ANALYTIC _FOG_VOLUMETRIC
			#include "Packages/com.unity.render-pipelines.universal/Shaders/LitForwardPass.hlsl"
			ENDHLSL
		}

		Pass
		{
			Name "GBuffer"
			Tags { "LightMode"="UniversalGBuffer" }
			HLSLPROGRAM
			#pragma target 4.5
			#pragma exclude_renderers gles3 glcore
			#pragma vertex LitGBufferPassVertex
			#pragma fragment LitGBufferPassFragment
			#pragma multi_compile_fragment _ _RENDER_PASS_ENABLED
			#pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
			#include "Packages/com.unity.render-pipelines.universal/Shaders/LitGBufferPass.hlsl"
			#include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/GBufferOutputFormat.hlsl"
			ENDHLSL
		}

		// A UsePass reference to XRMotionVectors makes this entire shader unsupported
		// in standalone players where URP strips the XR pass from Lit.
		UsePass "Universal Render Pipeline/Lit/ShadowCaster"
		UsePass "Universal Render Pipeline/Lit/DepthOnly"
		UsePass "Universal Render Pipeline/Lit/DepthNormals"
		UsePass "Universal Render Pipeline/Lit/MotionVectors"
	}
}

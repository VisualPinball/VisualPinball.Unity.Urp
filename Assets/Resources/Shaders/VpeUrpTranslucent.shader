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

		// URP's clusters name the lamps for a pixel themselves, and OpenGL ES has no room for these arrays nor many lamps.
		#if USE_CLUSTER_LIGHT_LOOP || defined(SHADER_API_GLES3)
			#define LAMPS_IN_SLICES 0
		#else
			#define LAMPS_IN_SLICES 1
		#endif
		#if LAMPS_IN_SLICES
		// The lamps in the order of URP's own arrays, but with all that most of them need side by side: position and
		// 1 / range^2, direction and cone offset, color and cone scale. Then which of them reach into which slice
		// of the ground plane. See UrpTransmissionLamps.cs.
		float4 _VpeLamps[3 * MAX_VISIBLE_LIGHTS];
		#define LAMP_SLICES 64
		float4 _VpeLampSliceMasks[2 * LAMP_SLICES * 2]; // 256 bits per slice, first along X, then along Z
		float4 _VpeLampSliceLayout; // xy: start, zw: slices per meter
		#endif

		uint ExcludedLayers(uint index)
		{
			return asuint(_VpeExcludedLayers[index / 4])[index % 4];
		}

		void AddTransmittedLamp(uint lightIndex, float4 positionAndInvRangeSqr, float4 directionAndConeOffset, float4 colorAndConeScale,
			float3 positionWS, half3 normalWS, uint layers, uint possibleLayers, half4 shadowMask, inout float3 irradiance)
		{
			float3 toLamp = positionAndInvRangeSqr.xyz - positionWS;
			float distanceSqr = dot(toLamp, toLamp);
			// Reject front-facing and out-of-range lamps before anything else is read for them.
			if (dot(toLamp, normalWS) >= 0 || distanceSqr * positionAndInvRangeSqr.w >= 1) return;
			distanceSqr = max(distanceSqr, HALF_MIN);
			float invDistance = rsqrt(distanceSqr);
			half3 direction = half3(toLamp * invDistance);
			half2 falloff = half2(positionAndInvRangeSqr.w, 0);
		#if defined(_LIGHT_FALLOFF_QUADRATIC)
			falloff.y = _AdditionalLightsAttenuation[lightIndex].y;
		#endif
			// The same terms as in URP's GetAdditionalPerObjectLight().
		#if (UNITY_PLATFORM_META_QUEST)
			float attenuation = DistanceAttenuation(distanceSqr, falloff, invDistance);
		#else
			float attenuation = DistanceAttenuation(distanceSqr, falloff);
		#endif
		#if !(META_QUEST_NO_SPOTLIGHTS_LIGHT_LOOP)
			attenuation *= AngleAttenuation(directionAndConeOffset.xyz, direction, half2(colorAndConeScale.w, directionAndConeOffset.w));
		#endif
			// The cone misses this point.
			if (attenuation <= 0) return;
			[branch] if (_VpeTransmissionLights.y != 0) {
				if ((possibleLayers & ExcludedLayers(lightIndex)) != 0) return;
			}
			if (_LIGHT_LAYERS) {
				if (!IsMatchingLightLayer(asuint(_AdditionalLightsLayerMasks[lightIndex]), layers)) return;
			}

			half shadow = AdditionalLightShadow(lightIndex, positionWS, direction,
				shadowMask, _AdditionalLightsOcclusionProbes[lightIndex], true);
			half3 color = colorAndConeScale.rgb * SampleAdditionalLightCookie(lightIndex, positionWS);
			half back = saturate(-dot(normalWS, direction));
			irradiance += color * (attenuation * shadow * back);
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
		#if !LAMPS_IN_SLICES
			LIGHT_LOOP_BEGIN(count)
				float4 position = _AdditionalLightsPosition[lightIndex];
				if (position.w == 0) continue; // directional
				float4 attenuation = _AdditionalLightsAttenuation[lightIndex];
				AddTransmittedLamp(lightIndex, float4(position.xyz, attenuation.x),
					float4(_AdditionalLightsSpotDir[lightIndex].xyz, attenuation.w), float4(_AdditionalLightsColor[lightIndex].rgb, attenuation.z),
					positionWS, normalWS, layers, possibleLayers, shadowMask, irradiance);
			LIGHT_LOOP_END
		#else
			// Only the lamps that reach into both of this point's slices.
			uint2 slice = (uint2)clamp((positionWS.xz - _VpeLampSliceLayout.xy) * _VpeLampSliceLayout.zw, 0, LAMP_SLICES - 1);
			slice.y += LAMP_SLICES;
			[loop] for (uint word = 0; word * 32 < count; word++) {
				// Convert before picking the component: picking can be float math, which drops lone low bits.
				uint lamps = asuint(_VpeLampSliceMasks[slice.x * 2 + word / 4])[word % 4]
					& asuint(_VpeLampSliceMasks[slice.y * 2 + word / 4])[word % 4];
				[loop] while (lamps != 0) {
					uint lightIndex = word * 32 + firstbitlow(lamps);
					lamps &= lamps - 1;
					AddTransmittedLamp(lightIndex, _VpeLamps[3 * lightIndex], _VpeLamps[3 * lightIndex + 1], _VpeLamps[3 * lightIndex + 2],
						positionWS, normalWS, layers, possibleLayers, shadowMask, irradiance);
				}
			}
		#endif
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

// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with this program. If not, see <https://www.gnu.org/licenses/>.

// ReSharper disable CheckNamespace

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UrpPipeline = UnityEngine.Rendering.Universal.UniversalRenderPipeline;
#if SURFACE_CACHE_SUPPORTED || UNITY_EDITOR
using UnityEngine.Rendering.UnifiedRayTracing;
#endif
using VisualPinball.Unity;

namespace VisualPinball.Unity.Urp
{
	/// <summary>
	/// Applies the host app's <see cref="VpeGraphicsSettings"/> to URP at runtime: the game camera's
	/// anti-aliasing and upscaler, global Volume bloom/SSR/Surface Cache GI/motion blur, the shadows of
	/// the lights around the table and the active pipeline's SSR/GTAO/Surface Cache GI renderer features.
	/// </summary>
	public sealed class UrpGraphicsApplier : IVpeGraphicsApplier
	{
		// Matches UnityEngine.Rendering.Universal.UniversalRenderPipeline.k_UpscalerId_FSR1.
		private const string UpscalerIdFsr1 = "amd.fsr1";

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		private static void Register()
		{
			RestoreUpscalerState();
			RestoreShadowState();
			RestoreVolumeOriginals();
			EnsureInitialBuildFeaturesCaptured();
			_upscaler = VpeUpscaler.Off;
			_antiAliasing = -1;
			RenderPipelineManager.activeRenderPipelineCreated -= OnRenderPipelineCreated;
			RenderPipelineManager.activeRenderPipelineCreated += OnRenderPipelineCreated;
			VpeGraphics.Register(new UrpGraphicsApplier());
			VpeGraphics.UpscalerSupport = IsUpscalerSupported;
			VpeGraphics.MotionBlurSupported = true;
			VpeGraphics.EffectSupport = IsEffectSupported;
			VpeGraphics.TierEffectSupport = IsEffectSupportedAt;
			VpeGraphics.EffectiveSettingsSource = DescribeEffective;
			VpeGraphics.RenderScaleSource = () => GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset p ? p.renderScale : 1f;
#if UNITY_EDITOR
			UnityEditor.EditorApplication.playModeStateChanged -= OnEditorPlayModeChanged;
			UnityEditor.EditorApplication.playModeStateChanged += OnEditorPlayModeChanged;
			// scripts recompiled while playing: what the assets were set up with is forgotten with this class
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= RestoreAssets;
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += RestoreAssets;
#endif
		}

#if UNITY_EDITOR
		private static readonly Dictionary<ScriptableRendererFeature, bool> OriginalFeatureStates = new();

		private static void OnEditorPlayModeChanged(UnityEditor.PlayModeStateChange state)
		{
			if (state != UnityEditor.PlayModeStateChange.ExitingPlayMode) return;
			RestoreAssets();
		}

		// The pipeline's assets as they were before play changed them: they are shared with the project.
		private static void RestoreAssets()
		{
			foreach (var item in OriginalFeatureStates) {
				if (item.Key == null) continue;
				var wasActive = item.Key.isActive;
				item.Key.SetActive(item.Value);
#if SURFACE_CACHE_SUPPORTED || UNITY_EDITOR
				if (item.Key is SurfaceCacheGIRendererFeature && wasActive && !item.Value) {
					item.Key.Create();
				}
#endif
			}
			OriginalFeatureStates.Clear();
			RestoreVolumeOriginals();
			RestoreUpscalerState();
			RestoreShadowState();
		}
#endif

		// What URP renders the camera with: the volume stack as it resolved it, the renderers' paths, the
		// renderer features that are active with what decides their cost, and the pipeline asset's shadow setup.
		private static string DescribeEffective(Camera camera)
		{
			var pipeline = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
			var stack = VolumeManager.instance.stack;
			var bloom = stack?.GetComponent<Bloom>();
			var blur = stack?.GetComponent<MotionBlur>();
			var features = new List<string>();
			var paths = new List<string>();
			var hasActiveGi = false;
			if (pipeline != null) {
				foreach (var renderer in pipeline.rendererDataList) {
					if (renderer == null) continue;
					if (renderer is UniversalRendererData universal) paths.Add(universal.renderingMode.ToString());
					foreach (var feature in renderer.rendererFeatures) {
						if (feature == null || !feature.isActive) continue;
						features.Add(feature.GetType().Name + DescribeFeature(feature, stack));
#if SURFACE_CACHE_SUPPORTED || UNITY_EDITOR
						if (feature is SurfaceCacheGIRendererFeature) hasActiveGi = true;
#endif
					}
				}
			}
			var shadowLights = 0;
			foreach (var light in UnityEngine.Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude)) {
				if (light.enabled && light.shadows != LightShadows.None) shadowLights++;
			}
			var text = string.Format(CultureInfo.InvariantCulture,
				"asset {0}; path {9}; aa {1}; bloom {2:0.###}; features {3}; shadows {4} light(s), {5} cascade(s), main map {6}; motion blur {7:0.##}; scale {8:0.###}",
				pipeline != null ? pipeline.name : "none",
				camera.TryGetComponent<UniversalAdditionalCameraData>(out var data) ? data.antialiasing.ToString() : "?",
				bloom != null && bloom.active ? bloom.intensity.value : 0f,
				features.Count > 0 ? string.Join("+", features) : "none",
				shadowLights, pipeline != null ? pipeline.shadowCascadeCount : 0, pipeline != null ? pipeline.mainLightShadowmapResolution : 0,
				blur != null && blur.active ? blur.intensity.value : 0f,
				pipeline != null ? pipeline.renderScale : 1f,
				paths.Count > 0 ? string.Join("+", paths) : "none");
			if (RenderPipelineManager.currentPipeline is UrpPipeline urp && !string.IsNullOrEmpty(urp.activeUpscalerName)) {
				text += $"; upscaler {urp.activeUpscalerName}";
			}
#if SURFACE_CACHE_SUPPORTED || UNITY_EDITOR
			var gi = stack?.GetComponent<SurfaceCacheGIVolumeOverride>();
			var giOn = hasActiveGi && HasSurfaceCacheRayTracingSupport() && gi != null && gi.enabled.value;
			text += giOn
				? $"; gi on ({SurfaceCacheBackendName()}, {gi.GetPresetQuality()})"
				: "; gi off";
#else
			text += "; gi off";
#endif
			return text;
		}

		// What a feature's cost hangs on: reflection mode/resolution/marching/steps, GTAO/SSAO quality and
		// pass timing, and Surface Cache GI backend/samples.
		internal static string DescribeFeature(ScriptableRendererFeature feature, VolumeStack stack)
		{
			switch (feature) {
				case ScreenSpaceReflectionRendererFeature ssrFeature: {
					var ssr = stack?.GetComponent<ScreenSpaceReflectionVolumeSettings>();
					if (ssr == null || ssr.mode.value == ScreenSpaceReflectionVolumeSettings.ReflectionMode.Disabled) {
						return " (disabled)";
					}
					return $" ({ssr.mode.value}, {ssr.resolution.value}, {ssr.marchingMethod.value}, {ssr.maxRaySteps.value} steps, {(ssrFeature.afterOpaque ? "after opaques" : "before opaques")})";
				}
				case ScreenSpaceAmbientOcclusion: {
					var ao = stack?.GetComponent<ScreenSpaceAmbientOcclusionVolumeOverride>();
					if (ao == null || !ao.IsActive()) {
						return " (inactive)";
					}
					var size = ao.downsample ? "half" : "full";
					var timing = ao.afterOpaque ? "after opaques" : "in the lighting";
					if (!ao.IsSSAOMode()) {
						var path = ao.useComputeShader
							? $"compute, {ao.directionCount}x{ao.stepCount}, {ao.spatialFilter}{(ao.temporalFilter ? "+temporal" : "")}"
							: $"fragment, {ao.sampleCount}";
						return $" (GTAO {ao.quality}, {size} size, {path}, {timing})";
					}
					return $" (SSAO {ao.quality}, {size} size, {ao.blurQuality} blur, {timing})";
				}
#if SURFACE_CACHE_SUPPORTED || UNITY_EDITOR
				case SurfaceCacheGIRendererFeature: {
					if (!HasSurfaceCacheRayTracingSupport()) {
						return " (unsupported)";
					}
					var gi = stack?.GetComponent<SurfaceCacheGIVolumeOverride>();
					if (gi == null || !gi.enabled.value) {
						return " (disabled)";
					}
					return $" ({SurfaceCacheBackendName()}, {gi.GetPresetQuality()}, intensity {gi.intensity.value.ToString("0.##", CultureInfo.InvariantCulture)}, {gi.lightTransportSampleCount.value} samples, {(gi.lightTransportMultiBounce.value ? "multi-bounce" : "single-bounce")})";
				}
#endif
				default:
					return "";
			}
		}

		// SSR, GTAO/SSAO and Surface Cache GI are renderer features of the pipeline asset's renderers,
		// which a tier can come without. Surface Cache GI also requires an inline ray tracing backend.
		private static bool IsEffectSupported(VpeEffect effect) => IsEffectSupported(GraphicsSettings.currentRenderPipeline, effect);

		// The same for a tier that isn't the active one: its asset says what it renders without a switch to it.
		private static bool IsEffectSupportedAt(int qualityLevel, VpeEffect effect)
			=> qualityLevel >= 0 && qualityLevel < QualitySettings.names.Length
				&& IsEffectSupported(QualitySettings.GetRenderPipelineAssetAt(qualityLevel) ?? GraphicsSettings.defaultRenderPipeline, effect);

		private static bool IsEffectSupported(RenderPipelineAsset renderPipeline, VpeEffect effect)
		{
			if (renderPipeline is not UniversalRenderPipelineAsset pipeline) {
				return false;
			}
			return effect switch {
				VpeEffect.ScreenSpaceReflections => HasBuildResourcesAndVariants(effect)
					&& HasRendererFeature<ScreenSpaceReflectionRendererFeature>(pipeline),
				VpeEffect.AmbientOcclusion => HasBuildResourcesAndVariants(effect)
					&& HasRendererFeature<ScreenSpaceAmbientOcclusion>(pipeline),
#if SURFACE_CACHE_SUPPORTED || UNITY_EDITOR
				VpeEffect.ScreenSpaceGlobalIllumination => HasBuildResourcesAndVariants(effect)
					&& HasSurfaceCacheRayTracingSupport()
					&& HasRendererFeature<SurfaceCacheGIRendererFeature>(pipeline),
#endif
				_ => false,
			};
		}

		// URP 17.7 strips both IRenderPipelineResources and shader variants for SSR, AO, and Surface Cache GI
		// when Strip Unused Variants is enabled and every instance of that feature is inactive at build time.
		// Snapshot the initial serialized active state and surviving build resources once before VPE toggles any feature off.
		private static bool _initialBuildFeaturesCaptured;
		private static bool _buildHasActiveSsr;
		private static bool _buildHasActiveAo;
		private static bool _buildHasActiveGi;
		private static bool _buildHasSsrResources;
		private static bool _buildHasAoResources;

		private static void EnsureInitialBuildFeaturesCaptured()
		{
			if (_initialBuildFeaturesCaptured) {
				return;
			}
			_initialBuildFeaturesCaptured = true;
			ScanBuildPipelineFeatures(GraphicsSettings.defaultRenderPipeline);
			ScanBuildPipelineFeatures(GraphicsSettings.currentRenderPipeline);
			for (var i = 0; i < QualitySettings.names.Length; i++) {
				ScanBuildPipelineFeatures(QualitySettings.GetRenderPipelineAssetAt(i));
			}
			_buildHasSsrResources = HasRenderPipelineResource("UnityEngine.Rendering.Universal.ScreenSpaceReflectionPersistentResources");
			_buildHasAoResources = HasRenderPipelineResource("UnityEngine.Rendering.Universal.ScreenSpaceAmbientOcclusionCoreResources");
		}

		private static bool HasRenderPipelineResource(string fullTypeName)
		{
			var type = typeof(UniversalRenderPipelineAsset).Assembly.GetType(fullTypeName);
			if (type == null) {
				return false;
			}
			var method = typeof(GraphicsSettings).GetMethod(
				nameof(GraphicsSettings.GetRenderPipelineSettings),
				BindingFlags.Public | BindingFlags.Static,
				null,
				Type.EmptyTypes,
				null);
			return method != null && method.MakeGenericMethod(type).Invoke(null, null) != null;
		}

		private static void ScanBuildPipelineFeatures(RenderPipelineAsset renderPipeline)
		{
			if (renderPipeline is not UniversalRenderPipelineAsset pipeline) {
				return;
			}
			foreach (var renderer in pipeline.rendererDataList) {
				if (renderer == null) {
					continue;
				}
				foreach (var feature in renderer.rendererFeatures) {
					if (feature == null || !feature.isActive) {
						continue;
					}
					switch (feature) {
						case ScreenSpaceReflectionRendererFeature:
							_buildHasActiveSsr = true;
							break;
						case ScreenSpaceAmbientOcclusion:
							_buildHasActiveAo = true;
							break;
#if SURFACE_CACHE_SUPPORTED || UNITY_EDITOR
						case SurfaceCacheGIRendererFeature:
							_buildHasActiveGi = true;
							break;
#endif
					}
				}
			}
		}

		private static bool HasBuildResourcesAndVariants(VpeEffect effect)
		{
#if UNITY_EDITOR
			return true;
#else
			EnsureInitialBuildFeaturesCaptured();
			return effect switch {
				VpeEffect.ScreenSpaceReflections => _buildHasActiveSsr || _buildHasSsrResources,
				VpeEffect.AmbientOcclusion => _buildHasActiveAo || _buildHasAoResources,
#if SURFACE_CACHE_SUPPORTED
				// SurfaceCacheGIRendererFeature is kept inactive in Edit Mode so URP's zero-GI pass
				// does not black out Scene/Game view ambient, while UrpUpscalerBuildResources activates it
				// during builds. RayTracingRenderPipelineResources is stripped by SurfaceCacheGIStripper
				// if and only if Surface Cache GI was stripped, making it authoritative even in incremental builds.
				VpeEffect.ScreenSpaceGlobalIllumination => _buildHasActiveGi
					|| (GraphicsSettings.TryGetRenderPipelineSettings<RayTracingRenderPipelineResources>(out var rtResources) && rtResources != null),
#endif
				_ => false,
			};
#endif
		}

		internal static bool HasSurfaceCacheRayTracingSupport()
		{
#if SURFACE_CACHE_SUPPORTED || UNITY_EDITOR
			return RayTracingContext.GetCapabilities(RayTracingBackend.Hardware).HasFlag(CapabilityMask.InlineRayTracing)
				|| RayTracingContext.GetCapabilities(RayTracingBackend.Compute).HasFlag(CapabilityMask.InlineRayTracing);
#else
			return false;
#endif
		}

		private static string SurfaceCacheBackendName()
		{
#if SURFACE_CACHE_SUPPORTED || UNITY_EDITOR
			if (RayTracingContext.GetCapabilities(RayTracingBackend.Hardware).HasFlag(CapabilityMask.InlineRayTracing)) {
				return "hardware";
			}
			if (RayTracingContext.GetCapabilities(RayTracingBackend.Compute).HasFlag(CapabilityMask.InlineRayTracing)) {
				return "compute";
			}
#endif
			return "unsupported";
		}

		private static bool HasRendererFeature<T>(UniversalRenderPipelineAsset pipeline) where T : ScriptableRendererFeature
		{
			foreach (var renderer in pipeline.rendererDataList) {
				if (renderer == null) {
					continue;
				}
				foreach (var feature in renderer.rendererFeatures) {
					if (feature is T) {
						return true;
					}
				}
			}
			return false;
		}

		// the user's choice (-1 = none yet, the camera keeps its own)
		private static int _antiAliasing = -1;
		private static VpeUpscaler _upscaler;
		private static int _upscalerQuality;
		// Default upscaler resolved by the active UniversalRenderPipeline instance before VPE overrode it,
		// and the ID VPE is currently enforcing (null when upscaling is Off).
		private static string _pipelineDefaultUpscalerId;
		private static string _appliedUpscalerId;

		private struct PipelineState
		{
			public float Scale;
			public int Msaa;
		}
		private struct CameraState { public bool PostProcessing, DynamicResolution; public VpeUpscaler LastUpscaler; public float LastScale; }
		private static readonly Dictionary<UniversalRenderPipelineAsset, PipelineState> PipelineStates = new();
		private static readonly Dictionary<Camera, CameraState> CameraStates = new();

		private static bool IsUpscalerSupported(VpeUpscaler upscaler) => upscaler switch {
			VpeUpscaler.Off => true,
			VpeUpscaler.Fsr1 => FSRUtils.IsSupported(),
			VpeUpscaler.Stp => STP.IsSupported(),
			_ => false,
		};

		// Ratios are absolute output-resolution fractions, not multiplied by the preset's render scale.
		private static float UpscalerScale(int quality) => Mathf.Clamp(quality, 0, 3) switch {
			0 => 1f / 1.5f,
			1 => 1f / 1.7f,
			2 => 0.5f,
			_ => 1f / 3f,
		};

		// A quality-tier swap constructs a new UniversalRenderPipeline, whose constructor resolves its upscaler
		// from the asset's m_UpscalerPriority list. Capture that default and re-apply VPE's active choice.
		private static void OnRenderPipelineCreated()
		{
			if (RenderPipelineManager.currentPipeline is not UrpPipeline urp) {
				return;
			}
			_pipelineDefaultUpscalerId = CurrentUpscalerId(urp);
			if (_appliedUpscalerId != null) {
				urp.SetUpscaler(_appliedUpscalerId);
			}
		}

		private static string CurrentUpscalerId(UrpPipeline urp)
		{
			if (urp == null) {
				return string.Empty;
			}
			var name = urp.activeUpscalerName;
			if (string.IsNullOrEmpty(name)) {
				return string.Empty;
			}
			foreach (var entry in UpscalerRegistry.s_RegisteredUpscalers) {
				if (entry.Value.DisplayName == name) {
					return entry.Key;
				}
			}
			return string.Empty;
		}

		private static void RestoreUpscalerState()
		{
			foreach (var item in PipelineStates) {
				if (item.Key == null) continue;
				RestorePipeline(item.Key, item.Value);
			}
			PipelineStates.Clear();
			_appliedUpscalerId = null;
			if (_pipelineDefaultUpscalerId != null && RenderPipelineManager.currentPipeline is UrpPipeline urp) {
				urp.SetUpscaler(_pipelineDefaultUpscalerId);
			}
			_pipelineDefaultUpscalerId = null;
			foreach (var item in CameraStates) {
				if (item.Key == null) continue;
				item.Key.allowDynamicResolution = item.Value.DynamicResolution;
				if (item.Key.TryGetComponent<UniversalAdditionalCameraData>(out var data)) data.renderPostProcessing = item.Value.PostProcessing;
			}
			CameraStates.Clear();
		}

		private static void RestorePipeline(UniversalRenderPipelineAsset pipeline, PipelineState original)
		{
			pipeline.renderScale = original.Scale;
			pipeline.msaaSampleCount = original.Msaa;
		}

		private static VpeUpscaler ApplyUpscaler(Camera camera, UniversalAdditionalCameraData data)
		{
			if (GraphicsSettings.currentRenderPipeline is not UniversalRenderPipelineAsset pipeline) return VpeUpscaler.Off;
			var urp = RenderPipelineManager.currentPipeline as UrpPipeline;
			if (!PipelineStates.TryGetValue(pipeline, out var original)) {
				original = new PipelineState { Scale = pipeline.renderScale, Msaa = pipeline.msaaSampleCount };
				PipelineStates.Add(pipeline, original);
			}
			if (_pipelineDefaultUpscalerId == null && urp != null) {
				_pipelineDefaultUpscalerId = CurrentUpscalerId(urp);
			}
			if (!CameraStates.TryGetValue(camera, out var cameraOriginal)) {
				cameraOriginal = new CameraState { PostProcessing = data.renderPostProcessing, DynamicResolution = camera.allowDynamicResolution, LastScale = original.Scale };
				CameraStates.Add(camera, cameraOriginal);
			}
			var effective = IsUpscalerSupported(_upscaler) ? _upscaler : VpeUpscaler.Off;
			// STP shares URP TAA's restriction against camera stacks and overlay cameras.
			if (effective == VpeUpscaler.Stp && (data.renderType == CameraRenderType.Overlay || data.cameraStack?.Count > 0 || CabinetProjection.EffectiveAntiAliasing(camera, VpeAntiAliasing.Taa) != VpeAntiAliasing.Taa)) effective = VpeUpscaler.Off;
			if (effective == VpeUpscaler.Off) {
				RestorePipeline(pipeline, original);
				_appliedUpscalerId = null;
				if (_pipelineDefaultUpscalerId != null && urp != null) {
					urp.SetUpscaler(_pipelineDefaultUpscalerId);
				}
				if (cameraOriginal.LastUpscaler != VpeUpscaler.Off || !Mathf.Approximately(cameraOriginal.LastScale, original.Scale)) data.resetHistory = true;
				cameraOriginal.LastUpscaler = VpeUpscaler.Off;
				cameraOriginal.LastScale = original.Scale;
				CameraStates[camera] = cameraOriginal;
				data.renderPostProcessing = cameraOriginal.PostProcessing;
				camera.allowDynamicResolution = cameraOriginal.DynamicResolution;
				return effective;
			}
			pipeline.renderScale = UpscalerScale(_upscalerQuality);
			pipeline.msaaSampleCount = effective == VpeUpscaler.Stp ? 1 : original.Msaa;
			_appliedUpscalerId = effective == VpeUpscaler.Stp ? STPIUpscaler.registeredId : UpscalerIdFsr1;
			urp?.SetUpscaler(_appliedUpscalerId);
			data.renderPostProcessing = true;
			camera.allowDynamicResolution = false;
			if (cameraOriginal.LastUpscaler != effective || !Mathf.Approximately(cameraOriginal.LastScale, pipeline.renderScale)) data.resetHistory = true;
			cameraOriginal.LastUpscaler = effective;
			cameraOriginal.LastScale = pipeline.renderScale;
			CameraStates[camera] = cameraOriginal;
			return effective;
		}

		public void Apply(VpeGraphicsSettings settings)
		{
			_antiAliasing = Mathf.Clamp(settings.AntiAliasing, 0, 3);
			_upscaler = (VpeUpscaler)settings.Upscaler;
			_upscalerQuality = Mathf.Clamp(settings.UpscalerQuality, 0, 3);
			ApplyCameraAntialiasing(Camera.main);
			ApplyVolume(settings);
			ApplyRendererFeatures(settings);
			_shadows = (VpeShadows)Mathf.Clamp(settings.Shadows, 0, 2);
			ApplyShadows();
		}

		// The lights around the table (the room's and the studio setups') are the only ones that cast shadows:
		// the lamps on the table never do. Off takes their shadows away; Low gives them hard edges, and the
		// main light one small cascade. What the lights and the pipeline asset were set up with is kept, for
		// High to give back.
		private const int LowShadowResolution = 1024;
		private static VpeShadows _shadows = VpeShadows.High;
		private static readonly Dictionary<Light, LightShadows> ShadowLights = new();
		private static readonly Dictionary<UniversalRenderPipelineAsset, (int Cascades, int Resolution)> ShadowPipelines = new();

		private static void RestoreShadowState()
		{
			foreach (var item in ShadowLights) {
				if (item.Key != null) item.Key.shadows = item.Value;
			}
			ShadowLights.Clear();
			foreach (var item in ShadowPipelines) {
				if (item.Key == null) continue;
				item.Key.shadowCascadeCount = item.Value.Cascades;
				item.Key.mainLightShadowmapResolution = item.Value.Resolution;
			}
			ShadowPipelines.Clear();
			_shadows = VpeShadows.High;
		}

		private static void ApplyShadows()
		{
			if (GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset pipeline) {
				if (_shadows == VpeShadows.Low) {
					if (!ShadowPipelines.ContainsKey(pipeline)) {
						ShadowPipelines[pipeline] = (pipeline.shadowCascadeCount, pipeline.mainLightShadowmapResolution);
					}
					pipeline.shadowCascadeCount = 1;
					pipeline.mainLightShadowmapResolution = Mathf.Min(LowShadowResolution, ShadowPipelines[pipeline].Resolution);
				} else if (ShadowPipelines.Remove(pipeline, out var original)) {
					pipeline.shadowCascadeCount = original.Cascades;
					pipeline.mainLightShadowmapResolution = original.Resolution;
				}
			}
			var gone = new List<Light>();
			foreach (var light in ShadowLights.Keys) {
				if (light == null) gone.Add(light);
			}
			foreach (var light in gone) {
				ShadowLights.Remove(light);
			}
			foreach (var light in UnityEngine.Object.FindObjectsByType<Light>(FindObjectsInactive.Include)) {
				ApplyLightShadows(light);
			}
		}

		/// <summary>
		/// Gives a light the shadows the graphics settings allow. For lights set up after the settings were
		/// applied, such as a studio setup's.
		/// </summary>
		internal static void ApplyLightShadows(Light light)
		{
			if (light == null) {
				return;
			}
			if (!ShadowLights.TryGetValue(light, out var original)) {
				if (light.shadows == LightShadows.None || _shadows == VpeShadows.High) {
					return; // casts none, or keeps what it has
				}
				original = light.shadows;
				ShadowLights[light] = original;
			}
			switch (_shadows) {
				case VpeShadows.Off:
					light.shadows = LightShadows.None;
					break;
				case VpeShadows.Low:
					light.shadows = LightShadows.Hard;
					break;
				default:
					light.shadows = original;
					ShadowLights.Remove(light);
					break;
			}
		}

		/// <summary>
		/// A light was set up anew with these shadows: what the settings kept of its earlier ones no longer
		/// applies.
		/// </summary>
		internal static void LightConfigured(Light light)
		{
			if (light != null) {
				ShadowLights.Remove(light);
			}
			ApplyLightShadows(light);
		}

		// What a volume parameter held before a setting overrode it, with the component it belongs to: a
		// setting that's turned up again gives the volume's own value back.
		private static readonly Dictionary<VolumeParameter, (VolumeComponent Owner, Action Restore)> Originals = new(new ByReference());
		private static readonly Dictionary<VolumeComponent, bool> OriginalComponentActive = new();
		private static readonly List<(VolumeProfile Profile, VolumeComponent Component)> AddedComponents = new();

		private static void RecordComponentActive(VolumeComponent component)
		{
			if (component != null && !OriginalComponentActive.ContainsKey(component)) {
				OriginalComponentActive[component] = component.active;
			}
		}

		private static T AddTrackedComponent<T>(VolumeProfile profile) where T : VolumeComponent
		{
			var component = profile.Add<T>();
			AddedComponents.Add((profile, component));
			return component;
		}

		// A volume parameter equals another one with the same value, and its hash changes with its value: as a
		// key it has to be the object itself.
		private sealed class ByReference : IEqualityComparer<VolumeParameter>
		{
			public bool Equals(VolumeParameter a, VolumeParameter b) => ReferenceEquals(a, b);
			public int GetHashCode(VolumeParameter parameter) => RuntimeHelpers.GetHashCode(parameter);
		}

		private static void Force<T>(VolumeComponent owner, VolumeParameter<T> parameter, T value)
		{
			if (!Originals.ContainsKey(parameter)) {
				var originalOverride = parameter.overrideState;
				var originalValue = parameter.value;
				Originals[parameter] = (owner, () => {
					parameter.value = originalValue;
					parameter.overrideState = originalOverride;
				});
			}
			parameter.Override(value);
		}

		private static void Release<T>(VolumeParameter<T> parameter)
		{
			if (Originals.Remove(parameter, out var original)) {
				original.Restore();
			}
		}

		internal static void RestoreVolumeOriginals()
		{
			foreach (var entry in Originals) {
				if (entry.Value.Owner != null) {
					entry.Value.Restore();
				}
			}
			Originals.Clear();
			foreach (var entry in OriginalComponentActive) {
				if (entry.Key != null) {
					entry.Key.active = entry.Value;
				}
			}
			OriginalComponentActive.Clear();
			for (var i = AddedComponents.Count - 1; i >= 0; i--) {
				var (profile, component) = AddedComponents[i];
				if (profile != null && component != null && profile.components.Remove(component)) {
					UnityEngine.Object.DestroyImmediate(component);
				}
			}
			AddedComponents.Clear();
		}

		private static void ForgetOrphanedOriginals()
		{
			var orphaned = new List<VolumeParameter>();
			foreach (var entry in Originals) {
				if (entry.Value.Owner == null) orphaned.Add(entry.Key);
			}
			foreach (var parameter in orphaned) {
				Originals.Remove(parameter);
			}
			var orphanedComponents = new List<VolumeComponent>();
			foreach (var entry in OriginalComponentActive) {
				if (entry.Key == null) orphanedComponents.Add(entry.Key);
			}
			foreach (var component in orphanedComponents) {
				OriginalComponentActive.Remove(component);
			}
			AddedComponents.RemoveAll(entry => entry.Profile == null || entry.Component == null);
		}

		internal static int ReflectionRaySteps(VpeReflectionQuality quality) => quality switch {
			VpeReflectionQuality.High => 64,
			VpeReflectionQuality.Medium => 32,
			_ => 16,
		};

		private static void ApplyReflectionQuality(VolumeProfile profile, bool reflectionsEnabled, VpeReflectionQuality quality)
		{
			if (!profile.TryGet<ScreenSpaceReflectionVolumeSettings>(out var ssr)) {
				if (!reflectionsEnabled) {
					return;
				}
				ssr = AddTrackedComponent<ScreenSpaceReflectionVolumeSettings>(profile);
			} else {
				RecordComponentActive(ssr);
			}
			ssr.active = true;
			if (!reflectionsEnabled) {
				Force(ssr, ssr.mode, ScreenSpaceReflectionVolumeSettings.ReflectionMode.Disabled);
				Release(ssr.maxRaySteps);
				Release(ssr.maxRayLength);
				Release(ssr.resolution);
				Release(ssr.upscalingMethod);
				Release(ssr.marchingMethod);
				Release(ssr.roughnessFilter);
				return;
			}
			var supportsHierarchical = SystemInfo.supportsComputeShaders;
			Force(ssr, ssr.mode, quality == VpeReflectionQuality.High
				? ScreenSpaceReflectionVolumeSettings.ReflectionMode.OpaquesAndTransparents
				: ScreenSpaceReflectionVolumeSettings.ReflectionMode.OpaquesOnly);
			Force(ssr, ssr.maxRaySteps, ReflectionRaySteps(quality));
			Force(ssr, ssr.maxRayLength, quality switch {
				VpeReflectionQuality.High => 30f,
				VpeReflectionQuality.Medium => 25f,
				_ => 15f,
			});
			Force(ssr, ssr.resolution, quality == VpeReflectionQuality.High
				? ScreenSpaceReflectionVolumeSettings.Resolution.Full
				: ScreenSpaceReflectionVolumeSettings.Resolution.Half);
			Force(ssr, ssr.upscalingMethod, quality == VpeReflectionQuality.Low
				? ScreenSpaceReflectionVolumeSettings.UpscalingMethod.Bilinear
				: ScreenSpaceReflectionVolumeSettings.UpscalingMethod.Bilateral);
			Force(ssr, ssr.marchingMethod, quality == VpeReflectionQuality.Low || !supportsHierarchical
				? ScreenSpaceReflectionVolumeSettings.MarchingMethod.Linear
				: ScreenSpaceReflectionVolumeSettings.MarchingMethod.Hierarchical);
			Force(ssr, ssr.roughnessFilter, quality == VpeReflectionQuality.High
				? ScreenSpaceReflectionVolumeSettings.RoughReflectionsQuality.GaussianBlur
				: ScreenSpaceReflectionVolumeSettings.RoughReflectionsQuality.BoxBlur);
		}

#if SURFACE_CACHE_SUPPORTED || UNITY_EDITOR
		private static void ApplySurfaceCacheGi(VolumeProfile profile, bool enabled)
		{
			if (!profile.TryGet<SurfaceCacheGIVolumeOverride>(out var gi)) {
				if (!enabled && !IsEffectSupported(VpeEffect.ScreenSpaceGlobalIllumination)) {
					return;
				}
				gi = AddTrackedComponent<SurfaceCacheGIVolumeOverride>(profile);
			} else {
				RecordComponentActive(gi);
			}
			gi.active = true;
			Force(gi, gi.enabled, enabled);
		}
#endif

		private static void ApplyRendererFeatures(VpeGraphicsSettings settings)
		{
			EnsureInitialBuildFeaturesCaptured();
			if (GraphicsSettings.currentRenderPipeline is not UniversalRenderPipelineAsset pipeline) {
				return;
			}
			var ssrEnabled = settings.ScreenSpaceReflections && HasBuildResourcesAndVariants(VpeEffect.ScreenSpaceReflections);
			var aoEnabled = settings.AmbientOcclusion && HasBuildResourcesAndVariants(VpeEffect.AmbientOcclusion);
			var giEnabled = settings.ScreenSpaceGlobalIllumination && HasSurfaceCacheRayTracingSupport()
				&& HasBuildResourcesAndVariants(VpeEffect.ScreenSpaceGlobalIllumination);
			foreach (var renderer in pipeline.rendererDataList) {
				if (renderer == null) {
					continue;
				}
				foreach (var feature in renderer.rendererFeatures) {
					if (feature == null) {
						continue;
					}
					switch (feature) {
						case ScreenSpaceReflectionRendererFeature:
							SetFeatureActive(feature, ssrEnabled);
							break;
						case ScreenSpaceAmbientOcclusion:
							SetFeatureActive(feature, aoEnabled);
							break;
#if SURFACE_CACHE_SUPPORTED || UNITY_EDITOR
						case SurfaceCacheGIRendererFeature:
							// Deactivate the feature when GI is off so it does not enqueue its zero-GI pass
							// (which replaces skybox ambient with black). Call Create() once after deactivation
							// because SetActive(false) stops AddRenderPasses from running ClearResources().
							var wasActive = feature.isActive;
							SetFeatureActive(feature, giEnabled);
							if (wasActive && !giEnabled) {
								feature.Create();
							}
							break;
#endif
					}
				}
			}
		}

		private static void SetFeatureActive(ScriptableRendererFeature feature, bool enabled)
		{
#if UNITY_EDITOR
			if (Application.isPlaying && !OriginalFeatureStates.ContainsKey(feature)) {
				OriginalFeatureStates.Add(feature, feature.isActive);
			}
#endif
			feature.SetActive(enabled);
		}

		/// <summary>The chosen anti-aliasing, or what the camera's cabinet projection allows instead.</summary>
		internal static void ApplyCameraAntialiasing(Camera camera)
		{
			if (camera == null || !camera.TryGetComponent<UniversalAdditionalCameraData>(out var data)) {
				return;
			}
			var upscaler = ApplyUpscaler(camera, data);
			if (_antiAliasing >= 0) {
				var requested = upscaler == VpeUpscaler.Stp ? VpeAntiAliasing.Taa : (VpeAntiAliasing)_antiAliasing;
				var aa = CabinetProjection.EffectiveAntiAliasing(camera, requested);
				data.antialiasing = aa switch {
					VpeAntiAliasing.Fxaa => AntialiasingMode.FastApproximateAntialiasing,
					VpeAntiAliasing.Smaa => AntialiasingMode.SubpixelMorphologicalAntiAliasing,
					VpeAntiAliasing.Taa => AntialiasingMode.TemporalAntiAliasing,
					_ => AntialiasingMode.None,
				};
			}
			if (data.antialiasing == AntialiasingMode.TemporalAntiAliasing) {
				ApplyTemporalAntialiasing(data);
			}
		}

		// With the whole table in view, wire ramps, rails and plastic edges are thinner than a pixel, and
		// URP's TAA defaults never settle on them: the jittered samples keep landing on and off, and its
		// history clamp rejects what it accumulated (HDRP's TAA has an anti-flicker term URP's lacks).
		// Measured on a still table at 432x768, against the defaults (High, 0.9 history, full jitter, 0.9
		// clamp), these cut the flickering pixels by about 3.5x and the strongly flickering ones by 7x,
		// with a slightly sharper result. More history (0.97) flickers even less, but risks trailing a fast ball.
		private static void ApplyTemporalAntialiasing(UniversalAdditionalCameraData data)
		{
			ref var taa = ref data.taaSettings;
			taa.quality = TemporalAAQuality.VeryHigh;
			taa.baseBlendFactor = 0.95f;
			taa.jitterScale = 0.5f;
			taa.varianceClampScale = 2f;
		}

		private static void ApplyVolume(VpeGraphicsSettings settings)
		{
			var volumes = UnityEngine.Object.FindObjectsByType<Volume>(FindObjectsInactive.Exclude);
			Volume best = null;
			foreach (var volume in volumes) {
				if (volume.isGlobal && volume.enabled && (best == null || volume.priority > best.priority)) {
					best = volume;
				}
			}
			ForgetOrphanedOriginals();
			var profile = best != null ? best.profile : null;
			if (profile == null) {
				return;
			}
			// The pipeline asset's own volume profile is the stack's default, and an inactive component hands
			// over to it: bloom that's off needs a component that stays active and says so.
			if (!profile.TryGet<Bloom>(out var bloom)) {
				if (!settings.Bloom) {
					bloom = AddTrackedComponent<Bloom>(profile);
				}
			} else {
				RecordComponentActive(bloom);
			}
			if (bloom != null) {
				bloom.active = true;
				if (settings.Bloom) {
					Release(bloom.intensity);
				} else {
					Force(bloom, bloom.intensity, 0f);
				}
			}
			ApplyReflectionQuality(profile, settings.ScreenSpaceReflections, (VpeReflectionQuality)Mathf.Clamp(settings.ReflectionQuality, 0, 2));
#if SURFACE_CACHE_SUPPORTED || UNITY_EDITOR
			ApplySurfaceCacheGi(profile, settings.ScreenSpaceGlobalIllumination && HasSurfaceCacheRayTracingSupport());
#endif
			// The camera stands still while the balls move, so the blur has to follow the objects' own motion.
			var level = (VpeMotionBlur)settings.MotionBlur;
			if (!profile.TryGet<MotionBlur>(out var motionBlur)) {
				if (level == VpeMotionBlur.Off) {
					return;
				}
				motionBlur = AddTrackedComponent<MotionBlur>(profile);
			} else {
				RecordComponentActive(motionBlur);
			}
			motionBlur.active = level != VpeMotionBlur.Off;
			motionBlur.mode.Override(MotionBlurMode.CameraAndObjects);
			motionBlur.quality.Override(MotionBlurQuality.Medium);
			// the share of the frame time the shutter stays open; High streaks a fast ball by less than half its width
			motionBlur.intensity.Override(level switch {
				VpeMotionBlur.Low => 0.15f,
				VpeMotionBlur.Medium => 0.3f,
				VpeMotionBlur.High => 0.45f,
				_ => 0f,
			});
		}
	}
}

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
using UnityEngine.SceneManagement;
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
			_vr = false;
			_vrCamera = null;
			ReleaseVrAsset(null, true);
			DestroyVrVolume();
			VpeVrGraphics.PipelineScalesResolution = true;
			RenderPipelineManager.activeRenderPipelineCreated -= OnRenderPipelineCreated;
			RenderPipelineManager.activeRenderPipelineCreated += OnRenderPipelineCreated;
			VpeVrGraphics.PipelineFixesEyeTargets = true;
			VpeVrGraphics.SessionStarting -= SeedVrAsset;
			VpeVrGraphics.SessionStarting += SeedVrAsset;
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
			// hidden and not saved, it would outlive this class, which knows it
			DestroyVrVolume(immediately: true);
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
			var shadowCascades = pipeline != null ? pipeline.shadowCascadeCount : 0;
			var shadowDistance = pipeline != null ? pipeline.shadowDistance : 0f;
			if (pipeline != null && _shadows != VpeShadows.Off && IsShadowRenderingCamera(camera)) {
				ResolveEffectiveShadowsForCamera(pipeline, camera, out shadowCascades, out shadowDistance);
			}
			var text = string.Format(CultureInfo.InvariantCulture,
				"asset {0}; path {9}; aa {1}; bloom {2:0.###}; features {3}; shadows {4} light(s), {5} cascade(s) to {10:0.##} m, main map {6}; motion blur {7:0.##}; scale {8:0.###}",
				pipeline != null ? pipeline.name : "none",
				camera.TryGetComponent<UniversalAdditionalCameraData>(out var data) ? data.antialiasing.ToString() : "?",
				bloom != null && bloom.active ? bloom.intensity.value : 0f,
				features.Count > 0 ? string.Join("+", features) : "none",
				shadowLights, shadowCascades, pipeline != null ? pipeline.mainLightShadowmapResolution : 0,
				blur != null && blur.active ? blur.intensity.value : 0f,
				pipeline != null ? pipeline.renderScale : 1f,
				paths.Count > 0 ? string.Join("+", paths) : "none",
				shadowDistance);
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
		// A headset never gets SSR, whatever its tier can do.
		private static bool IsEffectSupported(VpeEffect effect)
			=> !(effect == VpeEffect.ScreenSpaceReflections && VpeVrGraphics.AppliesTo(VpeGraphics.TargetCamera))
				&& IsEffectSupported(GraphicsSettings.currentRenderPipeline, effect);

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

		// What the asset had before VPE changed it, kept at the first change of any kind.
		private static PipelineState OriginalState(UniversalRenderPipelineAsset pipeline)
		{
			if (!PipelineStates.TryGetValue(pipeline, out var original)) {
				original = VrAssets.TryGetValue(pipeline, out var held)
					? new PipelineState { Scale = held.Scale, Msaa = held.Msaa }
					: new PipelineState { Scale = pipeline.renderScale, Msaa = pipeline.msaaSampleCount };
				PipelineStates.Add(pipeline, original);
			}
			return original;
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
			var original = OriginalState(pipeline);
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
			var cam = VpeGraphics.TargetCamera;
			// A headset renders its profile, and leaves out what it doesn't render, whatever the host asks for.
			// Among it the SSR feature, which renders one eye only: its eye index is commented out, it dispatches
			// one slice and uses view 0's matrices.
			_vr = VpeVrGraphics.AppliesTo(cam);
			settings = VpeVrGraphics.ForCamera(settings, cam);
			_antiAliasing = Mathf.Clamp(settings.AntiAliasing, 0, 3);
			_upscaler = (VpeUpscaler)settings.Upscaler;
			_upscalerQuality = Mathf.Clamp(settings.UpscalerQuality, 0, 3);
			// only here, where the settings go to the target: cabinet projection callbacks apply other cameras
			ReleaseVrCamera(_vr ? cam : null);
			_vrCamera = _vr ? cam : null;
			ApplyCameraAntialiasing(cam);
			ApplyVolume(settings);
			ApplyVrVolume(cam);
			ApplyRendererFeatures(settings);
			_shadows = (VpeShadows)Mathf.Clamp(settings.Shadows, 0, 2);
			ApplyShadows();
		}

		// The lights around the table (the room's and the studio setups') are the only ones that cast shadows:
		// the lamps on the table never do. Off takes their shadows away; Low gives them hard edges and a smaller
		// main map; High keeps soft shadows and full map resolution. Because URP renders directional shadow cascades
		// uncached every frame, desktop and cabinet views use a single cascade tightly fitted to the playfield,
		// cabinet/backbox, and any shadowed room geometry (mirroring HDRP's FitToPlayfield), expanding to 2 cascades
		// only when an extended room or XR setup requires broader shadow coverage. In a headset a room is around the table:
		// there, what only receives shadows counts no further than they can fall from what casts them. Original pipeline asset values
		// are preserved for Off, tier switches, and Editor exit.
		private const int LowShadowResolution = 1024;
		private const float ShadowDistanceMargin = 0.25f;
		private const float DefaultShadowDistance = 8f; // without a table or shadowed geometry to fit to
		private const float MinShadowDistance = 1f;
		private const float MaxShadowDistance = 50f;
		private const float SingleCascadeMaxDistance = 12f;
		private const float ExtendedRoomBoundsThreshold = 6f; // table+cabinet+backbox fits well under 6 m diagonal
		private const float MaxShadowRendererSize = 100f; // skip giant sky spheres/terrains while keeping large arcade/VR rooms
		// in a headset: how far around what casts shadows they are drawn on the floor and walls, at least and at most where a
		// low light throws them, and how far the head moves before the shadows are fitted to where it is again
		private const float ShadowReach = 2f;
		private const float MaxShadowThrow = 6f;
		private const float HeadStep = 0.25f;
		// in a headset: room renderers whose bounds are looked at per frame
		private const int RoomRenderersPerFrame = 32;
		private const int SingleShadowCascadeCount = 1;
		private const int ExtendedShadowCascadeCount = 2;

		private struct ShadowPipelineState
		{
			public int Cascades;
			public int Resolution;
			public float Distance;
			public float CascadeBorder;
		}

		private struct ShadowFitSnapshot : IEquatable<ShadowFitSnapshot>
		{
			public UniversalRenderPipelineAsset Pipeline;
			public VpeShadows Shadows;
			public Camera Camera;
			public Vector3 CameraPosition;
			public float CameraFarClip;
			public bool Stereo;
			public Matrix4x4 PlayfieldMatrix;
			public bool HasLocalBounds;
			public bool HasWorldBounds;
			public Vector3 ShadowThrow;

			public bool Equals(ShadowFitSnapshot other)
				=> ReferenceEquals(Pipeline, other.Pipeline)
					&& Shadows == other.Shadows
					&& ReferenceEquals(Camera, other.Camera)
					&& CameraPosition == other.CameraPosition
					&& Mathf.Approximately(CameraFarClip, other.CameraFarClip)
					&& Stereo == other.Stereo
					&& PlayfieldMatrix == other.PlayfieldMatrix
					&& HasLocalBounds == other.HasLocalBounds
					&& HasWorldBounds == other.HasWorldBounds
					&& ShadowThrow == other.ShadowThrow;
		}

		private struct TrackedRoomRenderer
		{
			public Renderer Renderer;
			public bool Active;
			public bool Casts;
			public Bounds Bounds;
		}

		private static VpeShadows _shadows = VpeShadows.High;
		private static readonly Dictionary<Light, LightShadows> ShadowLights = new();
		private static UniversalRenderPipelineAsset _savedShadowPipeline;
		private static ShadowPipelineState _savedShadowPipelineState;
		private static PlayfieldComponent _shadowPlayfield;
		private static Transform _shadowTableRoot;
		private static bool _hasLocalShadowBounds;
		private static Vector3 _shadowLocalMin;
		private static Vector3 _shadowLocalMax;
		private static bool _hasFallbackTableBounds;
		private static Vector3 _fallbackTableWorldMin;
		private static Vector3 _fallbackTableWorldMax;
		private static Matrix4x4 _lastFallbackTableMatrix;
		private static bool _hasRoomWorldBounds;
		private static Vector3 _roomWorldMin;
		private static Vector3 _roomWorldMax;
		// the same apart: what casts shadows, and what only receives them
		private static bool _hasRoomCasters;
		private static Vector3 _roomCastersMin;
		private static Vector3 _roomCastersMax;
		private static bool _hasRoomReceivers;
		private static Vector3 _roomReceiversMin;
		private static Vector3 _roomReceiversMax;
		private static int _nextRoomRenderer;
		private static readonly List<Light> DirectionalLights = new();
		private static Vector3 _fittedHeadPosition = Vector3.positiveInfinity;
		// the room whose lights have the settings' shadows
		private static Transform _litRoom;
		private static bool _shadowBoundsDirty;
		private static int _lastNonTableHierarchyCount = -1;
		private static int _lastBoundsCheckFrame = -1;
		private static readonly List<TrackedRoomRenderer> TrackedRoomRenderers = new();
		private static readonly List<GameObject> ReusableSceneRoots = new();
		private static bool _hasLastShadowFit;
		private static ShadowFitSnapshot _lastShadowFit;

		private static void InvalidateShadowFitCache()
		{
			_hasLastShadowFit = false;
			_lastShadowFit = default;
		}

		private static void RestoreSavedShadowPipeline()
		{
			if (_savedShadowPipeline != null) {
				_savedShadowPipeline.shadowCascadeCount = _savedShadowPipelineState.Cascades;
				_savedShadowPipeline.mainLightShadowmapResolution = _savedShadowPipelineState.Resolution;
				_savedShadowPipeline.shadowDistance = _savedShadowPipelineState.Distance;
				_savedShadowPipeline.cascadeBorder = _savedShadowPipelineState.CascadeBorder;
			}
			_savedShadowPipeline = null;
			_savedShadowPipelineState = default;
		}

		private static void RestoreBaselineForExcludedCamera(UniversalRenderPipelineAsset pipeline)
		{
			if (pipeline == null || !ReferenceEquals(_savedShadowPipeline, pipeline)) {
				return;
			}
			if (pipeline.shadowCascadeCount != _savedShadowPipelineState.Cascades) {
				pipeline.shadowCascadeCount = _savedShadowPipelineState.Cascades;
			}
			if (pipeline.mainLightShadowmapResolution != _savedShadowPipelineState.Resolution) {
				pipeline.mainLightShadowmapResolution = _savedShadowPipelineState.Resolution;
			}
			if (!Mathf.Approximately(pipeline.shadowDistance, _savedShadowPipelineState.Distance)) {
				pipeline.shadowDistance = _savedShadowPipelineState.Distance;
			}
			if (!Mathf.Approximately(pipeline.cascadeBorder, _savedShadowPipelineState.CascadeBorder)) {
				pipeline.cascadeBorder = _savedShadowPipelineState.CascadeBorder;
			}
			InvalidateShadowFitCache();
		}

		private static void ClearShadowBounds()
		{
			_shadowPlayfield = null;
			_shadowTableRoot = null;
			_hasLocalShadowBounds = false;
			_hasFallbackTableBounds = false;
			_lastFallbackTableMatrix = Matrix4x4.identity;
			TrackedRoomRenderers.Clear();
			DirectionalLights.Clear();
			RebuildWorldRoomBoundsFromTracked();
			_shadowBoundsDirty = false;
			_lastNonTableHierarchyCount = -1;
			_lastBoundsCheckFrame = -1;
		}

		private static void OnShadowSceneLoaded(Scene scene, LoadSceneMode mode) => _shadowBoundsDirty = true;
		private static void OnShadowSceneUnloaded(Scene scene) => _shadowBoundsDirty = true;

		// Sums Transform.hierarchyCount across top-level non-table roots in O(roots) with zero allocations,
		// detecting room additions/removals at any nesting depth without walking descendants or scanning on unchanged frames.
		private static int CountNonTableRootHierarchies()
		{
			var total = 0;
			var sceneCount = SceneManager.sceneCount;
			for (var i = 0; i < sceneCount; i++) {
				var scene = SceneManager.GetSceneAt(i);
				if (!scene.isLoaded) {
					continue;
				}
				ReusableSceneRoots.Clear();
				scene.GetRootGameObjects(ReusableSceneRoots);
				for (var j = 0; j < ReusableSceneRoots.Count; j++) {
					var root = ReusableSceneRoots[j];
					if (root == null) {
						continue;
					}
					var t = root.transform;
					if (_shadowTableRoot != null && ReferenceEquals(t, _shadowTableRoot)) {
						continue;
					}
					total += t.hierarchyCount;
				}
			}
			ReusableSceneRoots.Clear();
			return total;
		}

		private static bool TryGetActiveRoomRendererBounds(Renderer r, out Bounds bounds)
		{
			bounds = default;
			if (r == null || !r.enabled || r.forceRenderingOff || !r.gameObject.activeInHierarchy) {
				return false;
			}
			if (r.shadowCastingMode == ShadowCastingMode.Off && !r.receiveShadows) {
				return false;
			}
			bounds = r.bounds;
			var size = bounds.size;
			return size.sqrMagnitude > 1e-8f && size.magnitude < MaxShadowRendererSize;
		}

		// What the player in the headset carries around: the head's shadow and the controllers.
		private static Transform HeadsetRig()
		{
			var camera = VpeGraphics.TargetCamera;
			return camera != null && camera.stereoEnabled ? camera.transform.parent : null;
		}

		// Updates bounds of already-known room renderers (moving/animated props or toggled room meshes) without
		// rescanning the scene or rebuilding table bounds; in a headset, a few of them per frame.
		private static bool UpdateTrackedRoomBounds(bool stereo, out bool needsDiscovery)
		{
			needsDiscovery = false;
			var changed = false;
			var count = stereo ? Mathf.Min(RoomRenderersPerFrame, TrackedRoomRenderers.Count) : TrackedRoomRenderers.Count;
			for (var n = 0; n < count; n++) {
				var i = _nextRoomRenderer = (_nextRoomRenderer + 1) % TrackedRoomRenderers.Count;
				var entry = TrackedRoomRenderers[i];
				var r = entry.Renderer;
				if (r == null) {
					needsDiscovery = true;
					return false;
				}
				var active = TryGetActiveRoomRendererBounds(r, out var currentBounds);
				var casts = r.shadowCastingMode != ShadowCastingMode.Off;
				if (active != entry.Active || casts != entry.Casts) {
					entry.Active = active;
					entry.Casts = casts;
					entry.Bounds = active ? currentBounds : default;
					TrackedRoomRenderers[i] = entry;
					changed = true;
				} else if (active && currentBounds != entry.Bounds) {
					entry.Bounds = currentBounds;
					TrackedRoomRenderers[i] = entry;
					changed = true;
				}
			}
			if (!changed) {
				return false;
			}
			RebuildWorldRoomBoundsFromTracked();
			return true;
		}

		private static void RebuildWorldRoomBoundsFromTracked()
		{
			_hasRoomCasters = false;
			_hasRoomReceivers = false;
			for (var i = 0; i < TrackedRoomRenderers.Count; i++) {
				var entry = TrackedRoomRenderers[i];
				if (!entry.Active) {
					continue;
				}
				if (entry.Casts) {
					EncapsulateAxisAlignedBox(entry.Bounds.min, entry.Bounds.max, ref _roomCastersMin, ref _roomCastersMax, ref _hasRoomCasters);
				} else {
					EncapsulateAxisAlignedBox(entry.Bounds.min, entry.Bounds.max, ref _roomReceiversMin, ref _roomReceiversMax, ref _hasRoomReceivers);
				}
			}
			_hasRoomWorldBounds = false;
			if (_hasRoomCasters) {
				EncapsulateAxisAlignedBox(_roomCastersMin, _roomCastersMax, ref _roomWorldMin, ref _roomWorldMax, ref _hasRoomWorldBounds);
			}
			if (_hasRoomReceivers) {
				EncapsulateAxisAlignedBox(_roomReceiversMin, _roomReceiversMax, ref _roomWorldMin, ref _roomWorldMax, ref _hasRoomWorldBounds);
			}
		}

		// How far from what casts them, and to where, the light throws shadows, per meter that stands above the floor: the
		// lower the light, the further. Of the directional lights only the one URP takes as its main light throws any: the
		// scene's sun, else the brightest.
		private static Vector3 GetShadowThrow()
		{
			Light main = null;
			var sun = RenderSettings.sun;
			for (var i = 0; i < DirectionalLights.Count; i++) {
				var light = DirectionalLights[i];
				if (light == null || !light.isActiveAndEnabled || light.type != LightType.Directional) {
					continue;
				}
				if (light == sun) {
					main = light;
					break;
				}
				if (light.intensity > (main != null ? main.intensity : 0f)) {
					main = light;
				}
			}
			if (main == null || main.shadows == LightShadows.None) {
				return Vector3.zero;
			}
			var direction = main.transform.forward;
			// level or from below: as far as it gets
			return new Vector3(direction.x, 0f, direction.z) / Mathf.Max(-direction.y, 1e-3f);
		}

		// The room as the shadows have to cover it. In a headset, what only receives shadows (a floor of 18 m) counts up to
		// ShadowReach around the table and what else casts them, and further where a low light throws them.
		private static bool TryGetRoomBounds(bool stereo, Matrix4x4 playfieldMatrix, out Vector3 roomMin, out Vector3 roomMax)
		{
			if (!stereo || !_hasRoomReceivers) {
				roomMin = _roomWorldMin;
				roomMax = _roomWorldMax;
				return _hasRoomWorldBounds;
			}
			var hasCasters = false;
			var castersMin = Vector3.zero;
			var castersMax = Vector3.zero;
			if (_hasLocalShadowBounds && _shadowPlayfield != null) {
				EncapsulateTransformedBox(playfieldMatrix, _shadowLocalMin, _shadowLocalMax, ref castersMin, ref castersMax, ref hasCasters);
			}
			if (_hasFallbackTableBounds) {
				EncapsulateAxisAlignedBox(_fallbackTableWorldMin, _fallbackTableWorldMax, ref castersMin, ref castersMax, ref hasCasters);
			}
			if (_hasRoomCasters) {
				EncapsulateAxisAlignedBox(_roomCastersMin, _roomCastersMax, ref castersMin, ref castersMax, ref hasCasters);
			}
			var hasRoom = _hasRoomCasters;
			roomMin = _roomCastersMin;
			roomMax = _roomCastersMax;
			var height = Mathf.Max(0f, castersMax.y - _roomReceiversMin.y);
			var thrown = Vector3.ClampMagnitude(GetShadowThrow() * height, MaxShadowThrow);
			var reachedMin = Vector3.Max(_roomReceiversMin, castersMin + Vector3.Min(thrown, Vector3.one * -ShadowReach));
			var reachedMax = Vector3.Min(_roomReceiversMax, castersMax + Vector3.Max(thrown, Vector3.one * ShadowReach));
			if (hasCasters && reachedMin.x <= reachedMax.x && reachedMin.y <= reachedMax.y && reachedMin.z <= reachedMax.z) {
				EncapsulateAxisAlignedBox(reachedMin, reachedMax, ref roomMin, ref roomMax, ref hasRoom);
			}
			return hasRoom;
		}

		private static bool TryGetCombinedWorldBounds(bool stereo, Matrix4x4 playfieldMatrix, out Vector3 worldMin, out Vector3 worldMax)
		{
			var hasWorld = false;
			worldMin = Vector3.zero;
			worldMax = Vector3.zero;
			if (_hasFallbackTableBounds) {
				EncapsulateAxisAlignedBox(_fallbackTableWorldMin, _fallbackTableWorldMax, ref worldMin, ref worldMax, ref hasWorld);
			}
			if (TryGetRoomBounds(stereo, playfieldMatrix, out var roomMin, out var roomMax)) {
				EncapsulateAxisAlignedBox(roomMin, roomMax, ref worldMin, ref worldMax, ref hasWorld);
			}
			return hasWorld;
		}

		// Whether more than the table is around to draw shadows for. In a headset only what casts them counts: they fall
		// next to it.
		private static bool ComputeHasExtendedRoom(bool stereo, Matrix4x4 playfieldMatrix)
		{
			var hasCombined = false;
			var combinedMin = Vector3.zero;
			var combinedMax = Vector3.zero;
			if (_hasLocalShadowBounds && _shadowPlayfield != null) {
				EncapsulateTransformedBox(playfieldMatrix, _shadowLocalMin, _shadowLocalMax,
					ref combinedMin, ref combinedMax, ref hasCombined);
			}
			if (_hasFallbackTableBounds) {
				EncapsulateAxisAlignedBox(_fallbackTableWorldMin, _fallbackTableWorldMax,
					ref combinedMin, ref combinedMax, ref hasCombined);
			}
			if (stereo) {
				if (_hasRoomCasters) {
					EncapsulateAxisAlignedBox(_roomCastersMin, _roomCastersMax, ref combinedMin, ref combinedMax, ref hasCombined);
				}
			} else if (_hasRoomWorldBounds) {
				EncapsulateAxisAlignedBox(_roomWorldMin, _roomWorldMax,
					ref combinedMin, ref combinedMax, ref hasCombined);
			}
			return hasCombined && (combinedMax - combinedMin).magnitude > ExtendedRoomBoundsThreshold;
		}

		private static void UnsubscribeShadowCallbacks()
		{
			RenderPipelineManager.beginCameraRendering -= FitShadowsForCamera;
			SceneManager.sceneLoaded -= OnShadowSceneLoaded;
			SceneManager.sceneUnloaded -= OnShadowSceneUnloaded;
		}

		private static void RestoreShadowState()
		{
			UnsubscribeShadowCallbacks();
			ClearShadowBounds();
			InvalidateShadowFitCache();
			foreach (var item in ShadowLights) {
				if (item.Key != null) item.Key.shadows = item.Value;
			}
			ShadowLights.Clear();
			_litRoom = null;
			RestoreSavedShadowPipeline();
			_shadows = VpeShadows.High;
		}

		private static void ApplyShadows()
		{
			UnsubscribeShadowCallbacks();
			InvalidateShadowFitCache();
			var pipeline = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
			if (_shadows == VpeShadows.Off) {
				ClearShadowBounds();
				RestoreSavedShadowPipeline();
			} else {
				CaptureShadowBounds();
				ApplyShadowPipeline(pipeline, VpeGraphics.TargetCamera);
				// Fit per shadow-rendering camera before URP creates camera/shadow data so XR and spectator views never conflict.
				RenderPipelineManager.beginCameraRendering += FitShadowsForCamera;
				SceneManager.sceneLoaded += OnShadowSceneLoaded;
				SceneManager.sceneUnloaded += OnShadowSceneUnloaded;
			}
			ForgetDestroyedLights();
			foreach (var light in UnityEngine.Object.FindObjectsByType<Light>(FindObjectsInactive.Include)) {
				ApplyLightShadows(light);
			}
		}

		private static void ForgetDestroyedLights()
		{
			List<Light> gone = null;
			foreach (var light in ShadowLights.Keys) {
				if (light == null) (gone ??= new List<Light>()).Add(light);
			}
			if (gone != null) {
				foreach (var light in gone) {
					ShadowLights.Remove(light);
				}
			}
		}

		private static void CaptureShadowBounds()
		{
			_shadowPlayfield = UnityEngine.Object.FindAnyObjectByType<PlayfieldComponent>();
			_shadowTableRoot = null;
			_hasLocalShadowBounds = false;
			_hasFallbackTableBounds = false;
			_shadowBoundsDirty = false;
			TrackedRoomRenderers.Clear();
			DirectionalLights.Clear();
			foreach (var light in UnityEngine.Object.FindObjectsByType<Light>(FindObjectsInactive.Include)) {
				if (light.type == LightType.Directional) {
					DirectionalLights.Add(light);
				}
			}
			var headsetRig = HeadsetRig();

			var hasValidPlayfieldMatrix = false;
			var worldToPlayfield = Matrix4x4.identity;
			var localMin = Vector3.zero;
			var localMax = Vector3.zero;

			if (_shadowPlayfield != null) {
				var p0 = new Vector3(_shadowPlayfield.Left, _shadowPlayfield.Top, 0f).TranslateToWorld();
				var p1 = new Vector3(_shadowPlayfield.Right, _shadowPlayfield.Bottom, _shadowPlayfield.GlassHeight).TranslateToWorld();
				localMin = Vector3.Min(p0, p1);
				localMax = Vector3.Max(p0, p1);
				_hasLocalShadowBounds = true;

				var playfieldToWorld = _shadowPlayfield.transform.localToWorldMatrix;
				hasValidPlayfieldMatrix = Mathf.Abs(playfieldToWorld.determinant) > 1e-6f;
				if (hasValidPlayfieldMatrix) {
					worldToPlayfield = _shadowPlayfield.transform.worldToLocalMatrix;
				}
				var table = _shadowPlayfield.GetComponentInParent<TableComponent>();
				_shadowTableRoot = table != null ? table.transform : _shadowPlayfield.transform;
			}

			var fallbackTableMin = Vector3.zero;
			var fallbackTableMax = Vector3.zero;

			// Scan renderers on change-driven events: active table renderers (cabinet, backbox, ramps) stay
			// in playfield-local space (or separate fallback world bounds if the playfield transform is singular);
			// outside-table room renderers are tracked independently so moving/toggling them never overwrites table bounds.
			foreach (var renderer in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Include)) {
				if (renderer == null) {
					continue;
				}
				var isTableRenderer = _shadowTableRoot != null && renderer.transform.IsChildOf(_shadowTableRoot);
				if (isTableRenderer) {
					if (!renderer.enabled || !renderer.gameObject.activeInHierarchy) {
						continue;
					}
					if (renderer.shadowCastingMode == ShadowCastingMode.Off && !renderer.receiveShadows) {
						continue;
					}
					var bounds = renderer.bounds;
					if (bounds.size.sqrMagnitude <= 1e-8f || bounds.size.magnitude >= MaxShadowRendererSize) {
						continue;
					}
					if (hasValidPlayfieldMatrix) {
						EncapsulateTransformedBox(worldToPlayfield, bounds.min, bounds.max, ref localMin, ref localMax, ref _hasLocalShadowBounds);
					} else {
						EncapsulateAxisAlignedBox(bounds.min, bounds.max, ref fallbackTableMin, ref fallbackTableMax, ref _hasFallbackTableBounds);
					}
				} else if (headsetRig == null || !renderer.transform.IsChildOf(headsetRig)) {
					var active = TryGetActiveRoomRendererBounds(renderer, out var bounds);
					TrackedRoomRenderers.Add(new TrackedRoomRenderer {
						Renderer = renderer,
						Active = active,
						Casts = renderer.shadowCastingMode != ShadowCastingMode.Off,
						Bounds = active ? bounds : default,
					});
				}
			}

			_shadowLocalMin = localMin;
			_shadowLocalMax = localMax;
			_fallbackTableWorldMin = fallbackTableMin;
			_fallbackTableWorldMax = fallbackTableMax;
			_lastFallbackTableMatrix = _hasFallbackTableBounds && _shadowTableRoot != null
				? _shadowTableRoot.localToWorldMatrix
				: Matrix4x4.identity;
			RebuildWorldRoomBoundsFromTracked();
			_lastNonTableHierarchyCount = CountNonTableRootHierarchies();
			_lastBoundsCheckFrame = Time.frameCount;
		}

		private static void EncapsulateAxisAlignedBox(Vector3 bMin, Vector3 bMax, ref Vector3 min, ref Vector3 max, ref bool hasBounds)
		{
			if (!hasBounds) {
				min = bMin;
				max = bMax;
				hasBounds = true;
				return;
			}
			min = Vector3.Min(min, bMin);
			max = Vector3.Max(max, bMax);
		}

		private static void EncapsulateTransformedBox(Matrix4x4 matrix, Vector3 bMin, Vector3 bMax, ref Vector3 min, ref Vector3 max, ref bool hasBounds)
		{
			for (var i = 0; i < 8; i++) {
				var corner = matrix.MultiplyPoint3x4(new Vector3(
					(i & 1) == 0 ? bMin.x : bMax.x,
					(i & 2) == 0 ? bMin.y : bMax.y,
					(i & 4) == 0 ? bMin.z : bMax.z));
				if (!hasBounds) {
					min = corner;
					max = corner;
					hasBounds = true;
				} else {
					min = Vector3.Min(min, corner);
					max = Vector3.Max(max, corner);
				}
			}
		}

		private static void FitShadowsForCamera(ScriptableRenderContext context, Camera camera)
		{
			if (_shadows == VpeShadows.Off) {
				return;
			}
			var pipeline = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
			if (pipeline == null) {
				return;
			}
			if (!IsShadowRenderingCamera(camera)) {
				// Restore the tier's baseline so Editor Scene view / excluded cameras do not inherit the Game camera's tight fit.
				RestoreBaselineForExcludedCamera(pipeline);
				return;
			}
			if (!Application.isPlaying || Time.frameCount != _lastBoundsCheckFrame) {
				_lastBoundsCheckFrame = Time.frameCount;
				// Change-driven discovery only (no periodic full-scene polling or hierarchy walks): scene loads/unloads,
				// lighting/room setup changes, O(roots) hierarchy-count changes, destroyed playfield/room renderers,
				// or a moved table root while using singular-playfield fallback bounds.
				var fallbackTableMoved = _hasFallbackTableBounds
					&& (_shadowTableRoot == null || _shadowTableRoot.localToWorldMatrix != _lastFallbackTableMatrix);
				var needsDiscovery = _shadowBoundsDirty
					|| CountNonTableRootHierarchies() != _lastNonTableHierarchyCount
					|| (_hasLocalShadowBounds && _shadowPlayfield == null)
					|| fallbackTableMoved;
				if (!needsDiscovery && TrackedRoomRenderers.Count > 0) {
					if (UpdateTrackedRoomBounds(camera.stereoEnabled, out var roomRemoved)) {
						InvalidateShadowFitCache();
					}
					needsDiscovery = roomRemoved;
				}
				if (needsDiscovery) {
					InvalidateShadowFitCache();
					CaptureShadowBounds();
				}
			}
			ApplyShadowPipeline(pipeline, camera);
		}

		internal static float EffectiveShadowDistance(float assetDistance, float cameraFarClip)
			=> cameraFarClip > 0f ? Mathf.Min(assetDistance, cameraFarClip) : assetDistance;

		private static void ResolveEffectiveShadowsForCamera(UniversalRenderPipelineAsset pipeline, Camera camera,
			out int cascades, out float distance)
		{
			var original = ReferenceEquals(_savedShadowPipeline, pipeline)
				? _savedShadowPipelineState
				: new ShadowPipelineState {
					Cascades = pipeline.shadowCascadeCount,
					Resolution = pipeline.mainLightShadowmapResolution,
					Distance = pipeline.shadowDistance,
					CascadeBorder = pipeline.cascadeBorder,
				};
			var playfieldMatrix = _hasLocalShadowBounds && _shadowPlayfield != null
				? _shadowPlayfield.transform.localToWorldMatrix
				: Matrix4x4.identity;
			var stereo = camera.stereoEnabled;
			var hasWorldBounds = TryGetCombinedWorldBounds(stereo, playfieldMatrix, out var worldMin, out var worldMax);
			var hasExtendedRoom = ComputeHasExtendedRoom(stereo, playfieldMatrix);
			ComputeShadowFit(stereo ? FittedHeadPosition(camera.transform.position) : camera.transform.position, camera.farClipPlane, playfieldMatrix,
				_shadowLocalMin, _shadowLocalMax, _hasLocalShadowBounds,
				worldMin, worldMax, hasWorldBounds,
				original.CascadeBorder, original.Distance, stereo,
				out var assetDistance, out _);
			distance = EffectiveShadowDistance(assetDistance, camera.farClipPlane);
			cascades = ResolveShadowCascadeCount(_shadows, distance, stereo, hasExtendedRoom, original.Cascades, original.Distance);
		}

		private static bool IsShadowRenderingCamera(Camera cam)
		{
			if (cam == null || (cam.cameraType != CameraType.Game && cam.cameraType != CameraType.VR)) {
				return false;
			}
			return !cam.TryGetComponent<UniversalAdditionalCameraData>(out var data) || data.renderShadows;
		}

		private static void ApplyShadowPipeline(UniversalRenderPipelineAsset pipeline, Camera camera)
		{
			if (pipeline == null || _shadows == VpeShadows.Off) {
				return;
			}
			if (!ReferenceEquals(_savedShadowPipeline, pipeline)) {
				RestoreSavedShadowPipeline();
				_savedShadowPipeline = pipeline;
				_savedShadowPipelineState = new ShadowPipelineState {
					Cascades = pipeline.shadowCascadeCount,
					Resolution = pipeline.mainLightShadowmapResolution,
					Distance = pipeline.shadowDistance,
					CascadeBorder = pipeline.cascadeBorder,
				};
				InvalidateShadowFitCache();
			}

			var activeCamera = IsShadowRenderingCamera(camera) ? camera : null;
			var playfieldMatrix = _hasLocalShadowBounds && _shadowPlayfield != null
				? _shadowPlayfield.transform.localToWorldMatrix
				: Matrix4x4.identity;
			var original = _savedShadowPipelineState;
			var stereo = activeCamera != null && activeCamera.stereoEnabled;
			var hasWorldBounds = TryGetCombinedWorldBounds(stereo, playfieldMatrix, out var worldMin, out var worldMax);
			var cameraPosition = activeCamera != null ? activeCamera.transform.position : Vector3.zero;
			if (stereo) {
				cameraPosition = _fittedHeadPosition = FittedHeadPosition(cameraPosition);
			}
			var cameraFarClip = activeCamera != null ? activeCamera.farClipPlane : 0f;
			var snapshot = new ShadowFitSnapshot {
				Pipeline = pipeline,
				Shadows = _shadows,
				Camera = activeCamera,
				CameraPosition = cameraPosition,
				CameraFarClip = cameraFarClip,
				Stereo = stereo,
				PlayfieldMatrix = playfieldMatrix,
				HasLocalBounds = _hasLocalShadowBounds && activeCamera != null,
				HasWorldBounds = hasWorldBounds && activeCamera != null,
				ShadowThrow = stereo ? GetShadowThrow() : Vector3.zero,
			};
			if (_hasLastShadowFit && _lastShadowFit.Equals(snapshot)) {
				return;
			}
			var hasExtendedRoom = ComputeHasExtendedRoom(stereo, playfieldMatrix);
			ComputeShadowFit(cameraPosition, cameraFarClip, playfieldMatrix,
				_shadowLocalMin, _shadowLocalMax, snapshot.HasLocalBounds,
				worldMin, worldMax, snapshot.HasWorldBounds,
				original.CascadeBorder, original.Distance, stereo,
				out var assetDistance, out var effectiveBorder);
			var effectiveDistance = EffectiveShadowDistance(assetDistance, cameraFarClip);
			var cascades = ResolveShadowCascadeCount(_shadows, effectiveDistance, stereo, hasExtendedRoom, original.Cascades, original.Distance);
			WriteShadowPipeline(pipeline, cascades, assetDistance, effectiveBorder, original.Resolution);
			_lastShadowFit = snapshot;
			_hasLastShadowFit = true;
		}

		// Where the head was when the shadows were fitted to it last, until it's HeadStep away from there: it's never quite
		// still, and shadows fitted anew with every frame shimmer.
		private static Vector3 FittedHeadPosition(Vector3 position)
			=> (position - _fittedHeadPosition).sqrMagnitude <= HeadStep * HeadStep ? _fittedHeadPosition : position;

		private static void WriteShadowPipeline(UniversalRenderPipelineAsset pipeline, int cascades, float distance, float cascadeBorder, int originalResolution)
		{
			var resolution = _shadows == VpeShadows.Low
				? Mathf.Min(LowShadowResolution, originalResolution)
				: originalResolution;
			if (pipeline.shadowCascadeCount != cascades) {
				pipeline.shadowCascadeCount = cascades;
			}
			if (pipeline.mainLightShadowmapResolution != resolution) {
				pipeline.mainLightShadowmapResolution = resolution;
			}
			if (!Mathf.Approximately(pipeline.shadowDistance, distance)) {
				pipeline.shadowDistance = distance;
			}
			if (!Mathf.Approximately(pipeline.cascadeBorder, cascadeBorder)) {
				pipeline.cascadeBorder = cascadeBorder;
			}
		}

		private static float FarthestTransformedBoxCornerDistanceSq(Vector3 cameraPosition, Matrix4x4 matrix, Vector3 min, Vector3 max)
		{
			var farthestSq = 0f;
			for (var i = 0; i < 8; i++) {
				var worldCorner = matrix.MultiplyPoint3x4(new Vector3(
					(i & 1) == 0 ? min.x : max.x,
					(i & 2) == 0 ? min.y : max.y,
					(i & 4) == 0 ? min.z : max.z));
				var distSq = (worldCorner - cameraPosition).sqrMagnitude;
				if (distSq > farthestSq) {
					farthestSq = distSq;
				}
			}
			return farthestSq;
		}

		private static float FarthestWorldBoxCornerDistanceSq(Vector3 cameraPosition, Vector3 min, Vector3 max)
		{
			var farthestSq = 0f;
			for (var i = 0; i < 8; i++) {
				var worldCorner = new Vector3(
					(i & 1) == 0 ? min.x : max.x,
					(i & 2) == 0 ? min.y : max.y,
					(i & 4) == 0 ? min.z : max.z);
				var distSq = (worldCorner - cameraPosition).sqrMagnitude;
				if (distSq > farthestSq) {
					farthestSq = distSq;
				}
			}
			return farthestSq;
		}

		// Computes URP shadowDistance and effective cascadeBorder so URP's linear distance fade
		// (starting at min(shadowDistance, camera.farClipPlane) * (1 - cascadeBorder)) never clips
		// the farthest playfield, cabinet, or room corner while preserving authored XR fade ranges.
		internal static void ComputeShadowFit(Vector3 cameraPosition, float cameraFarClip, Matrix4x4 playfieldMatrix,
			Vector3 localMin, Vector3 localMax, bool hasLocalBounds,
			Vector3 worldMin, Vector3 worldMax, bool hasWorldBounds,
			float originalCascadeBorder, float originalDistance, bool stereo,
			out float shadowDistance, out float effectiveBorder)
		{
			var maxDistance = stereo ? Mathf.Max(MaxShadowDistance, originalDistance) : MaxShadowDistance;
			var border = Mathf.Clamp01(originalCascadeBorder);
			effectiveBorder = border;

			if (hasLocalBounds || hasWorldBounds) {
				var farthestSq = 0f;
				if (hasLocalBounds) {
					farthestSq = FarthestTransformedBoxCornerDistanceSq(cameraPosition, playfieldMatrix, localMin, localMax);
				}
				if (hasWorldBounds) {
					var worldSq = FarthestWorldBoxCornerDistanceSq(cameraPosition, worldMin, worldMax);
					if (worldSq > farthestSq) {
						farthestSq = worldSq;
					}
				}
				var geometryRequired = Mathf.Sqrt(farthestSq) + ShadowDistanceMargin + (stereo ? HeadStep : 0f);
				var desiredDistance = border >= 1f - 1e-4f
					? geometryRequired
					: geometryRequired / (1f - border);
				if (stereo) {
					// Preserve an authored XR shadow range as a floor on the final distance without turning its fade into a hard cutoff.
					desiredDistance = Mathf.Max(desiredDistance, originalDistance);
				}
				shadowDistance = Mathf.Clamp(desiredDistance, MinShadowDistance, maxDistance);

				// URP clamps effective shadow distance to camera.farClipPlane and starts fading at limit * (1 - border).
				var effectiveLimit = cameraFarClip > 0f
					? Mathf.Min(shadowDistance, cameraFarClip)
					: shadowDistance;
				if (border >= 1f - 1e-4f) {
					effectiveBorder = 0f;
				} else if (effectiveLimit * (1f - border) < geometryRequired) {
					effectiveBorder = geometryRequired < effectiveLimit
						? Mathf.Clamp(1f - geometryRequired / effectiveLimit, 0f, border)
						: 0f;
				}
				return;
			}

			var fallback = stereo ? originalDistance : Mathf.Min(originalDistance, DefaultShadowDistance);
			shadowDistance = Mathf.Clamp(fallback, MinShadowDistance, maxDistance);
		}

		internal static int ResolveShadowCascadeCount(VpeShadows shadows, float shadowDistance, bool stereo,
			bool hasExtendedRoom, int originalCascades, float originalDistance)
		{
			if (shadows == VpeShadows.Low) {
				return SingleShadowCascadeCount;
			}
			var needsRoomCascades = hasExtendedRoom && (stereo || shadowDistance > SingleCascadeMaxDistance);
			var stereoAuthoredExtended = stereo && (originalCascades > SingleShadowCascadeCount || originalDistance > DefaultShadowDistance);
			return needsRoomCascades || stereoAuthoredExtended
				? ExtendedShadowCascadeCount
				: SingleShadowCascadeCount;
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
		/// A room was shown or moved: a new one's lights get the shadows the graphics settings allow.
		/// </summary>
		internal static void RoomPlaced(Transform root)
		{
			if (root == null || root == _litRoom) {
				return;
			}
			_litRoom = root;
			_shadowBoundsDirty = true;
			ForgetDestroyedLights();
			foreach (var light in root.GetComponentsInChildren<Light>(true)) {
				ApplyLightShadows(light);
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
			_shadowBoundsDirty = true;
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
			var ssrEnabled = !_vr && settings.ScreenSpaceReflections && HasBuildResourcesAndVariants(VpeEffect.ScreenSpaceReflections);
			var aoEnabled = settings.AmbientOcclusion && HasBuildResourcesAndVariants(VpeEffect.AmbientOcclusion);
			var giEnabled = !_vr && settings.ScreenSpaceGlobalIllumination && HasSurfaceCacheRayTracingSupport()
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

		// Whether the settings went to a headset's camera.
		private static bool _vr;

		// The pipeline assets a VR profile set the MSAA and the render scale of, with what they had before VPE
		// changed them. URP renders a headset at its asset's render scale, not the eye textures' scale.
		private static readonly System.Collections.Generic.Dictionary<UniversalRenderPipelineAsset, (int Msaa, float Scale)> VrAssets = new();

		// Gives the assets other than the one a profile now holds their MSAA and scale back. The current asset's
		// was just set by the upscaler again, from the same original, unless it didn't run.
		private static void ReleaseVrAsset(UniversalRenderPipelineAsset held, bool upscalerSkipped)
		{
			if (VrAssets.Count == 0) {
				return;
			}
			var current = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
			var released = new System.Collections.Generic.List<UniversalRenderPipelineAsset>();
			foreach (var item in VrAssets) {
				if (item.Key == held) {
					continue;
				}
				if (item.Key != null && (item.Key != current || upscalerSkipped)) {
					item.Key.msaaSampleCount = item.Value.Msaa;
					item.Key.renderScale = item.Value.Scale;
				}
				released.Add(item.Key);
			}
			foreach (var asset in released) {
				VrAssets.Remove(asset);
			}
		}

		// before an XR display's first frame: the pipeline asset (the VR level's, selected by then) has the session's MSAA
		// and scale already, so the eye targets aren't made twice; given back as the profile's are
		private static void SeedVrAsset()
		{
			if (GraphicsSettings.currentRenderPipeline is not UniversalRenderPipelineAsset pipeline) {
				return;
			}
			var original = OriginalState(pipeline);
			VrAssets[pipeline] = (original.Msaa, original.Scale);
			pipeline.msaaSampleCount = VpeVrGraphics.SessionMsaaSamples;
			pipeline.renderScale = VpeVrGraphics.SessionResolutionScale;
		}

		/// <summary>The chosen anti-aliasing, or what the camera's cabinet projection allows instead.</summary>
		internal static void ApplyCameraAntialiasing(Camera camera)
		{
			// The headset's camera only: cabinet projection callbacks apply other cameras too, which wait for the
			// desktop, since they share the pipeline asset the profile holds.
			var vr = _vr && camera != null && camera == _vrCamera;
			if (_vr && !vr && camera != null) {
				return;
			}
			if (camera == null) {
				ReleaseVrAsset(null, true);
				return;
			}
			UniversalAdditionalCameraData data;
			if (vr) {
				// a headset's camera gets its anti-aliasing, whether it was set up for URP or not
				data = camera.GetUniversalAdditionalCameraData();
			} else if (!camera.TryGetComponent(out data)) {
				ReleaseVrAsset(null, true);
				return;
			}
			var upscaler = ApplyUpscaler(camera, data);
			// A VR profile's MSAA and resolution scale, on the pipeline asset, which the upscaler gave its own back
			// to just above; it's what the asset had again once the profile no longer applies, or another asset
			// renders.
			UniversalRenderPipelineAsset held = null;
			if (vr && VpeVrGraphics.Active && GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset pipeline) {
				var original = OriginalState(pipeline);
				VrAssets[pipeline] = (original.Msaa, original.Scale);
				// the session's: a change mid-session would make the eye targets again, which D3D12 doesn't survive
				pipeline.msaaSampleCount = VpeVrGraphics.SessionMsaaSamples;
				pipeline.renderScale = VpeVrGraphics.SessionResolutionScale;
				held = pipeline;
			}
			ReleaseVrAsset(held, false);
			// the table's look (bloom, tone mapping) is a post-process; the upscaler gives the camera its own
			// switch back on the next apply
			if (vr) {
				data.renderPostProcessing = true;
				// URP leaves TAA out on a camera that allows dynamic resolution; same restore
				camera.allowDynamicResolution = false;
			}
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

		// The headset's camera the profile turned post-processing on and dynamic resolution off for. Another
		// camera's apply doesn't reach it, so it gets its own values back when the settings go elsewhere.
		private static Camera _vrCamera;

		private static void ReleaseVrCamera(Camera keep)
		{
			if (ReferenceEquals(_vrCamera, null) || _vrCamera == keep) {
				return;
			}
			if (_vrCamera != null && CameraStates.TryGetValue(_vrCamera, out var original)) {
				_vrCamera.allowDynamicResolution = original.DynamicResolution;
				if (_vrCamera.TryGetComponent<UniversalAdditionalCameraData>(out var data)) {
					data.renderPostProcessing = original.PostProcessing;
				}
			}
			_vrCamera = null;
		}

		// What a headset leaves out of the volumes, in a volume of its own above all others, so the tables'
		// profiles keep what they say: no depth of field and no motion blur. Exists while the settings go to a
		// headset.
		private static Volume _vrVolume;

		private static void ApplyVrVolume(Camera cam)
		{
			if (!_vr) {
				DestroyVrVolume();
				return;
			}
			var mask = cam != null && cam.TryGetComponent<UniversalAdditionalCameraData>(out var data) ? (int)data.volumeLayerMask : 1;
			if (mask == 0) {
				DestroyVrVolume(); // the camera sees no volume
				return;
			}
			if (_vrVolume == null) {
				var go = new GameObject("VPE VR Volume") { hideFlags = HideFlags.HideAndDontSave };
				if (Application.isPlaying) {
					UnityEngine.Object.DontDestroyOnLoad(go);
				}
				_vrVolume = go.AddComponent<Volume>();
				_vrVolume.isGlobal = true;
				_vrVolume.priority = float.MaxValue;
				var profile = ScriptableObject.CreateInstance<VolumeProfile>();
				profile.hideFlags = HideFlags.HideAndDontSave;
				profile.name = "VPE VR";
				var dof = profile.Add<DepthOfField>();
				dof.mode.Override(DepthOfFieldMode.Off);
				var blur = profile.Add<MotionBlur>();
				blur.intensity.Override(0f);
				_vrVolume.sharedProfile = profile;
			}
			// on a layer the camera sees: its lowest
			var layer = 0;
			while ((mask & (1 << layer)) == 0) {
				layer++;
			}
			_vrVolume.gameObject.layer = layer;
		}

		private static void DestroyVrVolume(bool immediately = false)
		{
			if (ReferenceEquals(_vrVolume, null)) {
				return;
			}
			if (_vrVolume != null) {
				var profile = _vrVolume.sharedProfile;
				var go = _vrVolume.gameObject;
				// the profile doesn't take its components along
				var components = profile != null ? profile.components.ToArray() : System.Array.Empty<VolumeComponent>();
				if (Application.isPlaying && !immediately) {
					UnityEngine.Object.Destroy(go);
					UnityEngine.Object.Destroy(profile);
					foreach (var component in components) {
						UnityEngine.Object.Destroy(component);
					}
				} else {
					UnityEngine.Object.DestroyImmediate(go);
					UnityEngine.Object.DestroyImmediate(profile);
					foreach (var component in components) {
						UnityEngine.Object.DestroyImmediate(component);
					}
				}
			}
			_vrVolume = null;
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
				if (volume.isGlobal && volume.enabled && volume != _vrVolume && (best == null || volume.priority > best.priority)) {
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
			// in VR, reflections are off and the VR volume turns the blur off above the table's volume, which keeps
			// what it had
			if (_vr) {
				return;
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

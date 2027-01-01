// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;
using Object = UnityEngine.Object;

namespace VisualPinball.Unity.Urp
{
	/// <summary>
	/// Shares the camera's visible lights with translucent plastics, enables insert cover refraction only when the camera supplies both
	/// scene buffers, and enqueues lightweight RenderGraph passes that hoist the 5-tap mip-6 sky average from
	/// <c>InsertOptics.hlsl</c> into a 1x1 <c>R32_SFloat</c> texture (<c>_VpeSkyAverageTex</c>) after all
	/// <c>beginCameraRendering</c> callbacks and per-camera shader setup have completed.
	/// </summary>
	public static class UrpInsertRendering
	{
		private static readonly int SceneColorAvailable = Shader.PropertyToID("_VpeInsertSceneColorAvailable");
		private static readonly int TransmissionLights = Shader.PropertyToID("_VpeTransmissionLights");
		private static readonly int ExcludedLayers = Shader.PropertyToID("_VpeExcludedLayers");
		private static readonly int Lamps = Shader.PropertyToID("_VpeLamps");
		private static readonly int LampSliceMasks = Shader.PropertyToID("_VpeLampSliceMasks");
		private static readonly int LampSliceLayout = Shader.PropertyToID("_VpeLampSliceLayout");
		private static readonly HashSet<ScriptableRenderer> EnqueuedRenderers = new();

		private static ComputeSkyAveragePass _computePass;
		private static ResetSkyAveragePass _resetPass;
		private static ComputeShader _shader;
		private static int _cubeKernel = -1;
		private static bool _shaderLoadAttempted;
		private static RenderTexture _skyAverageTex;
		private static bool _registered;

		private sealed class ComputePassData
		{
			public int AdditionalLightCount;
			public bool HasMaskedLights;
			public bool HasLamps;
			public readonly UrpTransmissionLamps Lamps = new();
			public readonly Vector4[] Exclusions = new Vector4[(UnityEngine.Rendering.Universal.UniversalRenderPipeline.maxVisibleAdditionalLights + 3) / 4];
			public bool Valid;
			public ComputeShader Shader;
			public int Kernel;
			public Texture DefaultCube;
			public Vector4 DecodeHdr;
			public RenderTexture Target;
		}

		private sealed class ResetPassData
		{
		}

		private sealed class ComputeSkyAveragePass : ScriptableRenderPass
		{
			private ScriptableRenderer _lastRecordedRenderer;

			public ComputeSkyAveragePass()
			{
				renderPassEvent = RenderPassEvent.BeforeRendering;
				requiresIntermediateTexture = false;
			}

			public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
			{
				var cameraData = frameData.Get<UniversalCameraData>();
				_lastRecordedRenderer = cameraData.renderer;
				var camera = cameraData.camera;
				var isOffscreenDepth = camera != null && camera.targetTexture != null && camera.targetTexture.format == RenderTextureFormat.Depth;
				var valid = false;
				Texture defaultCube = null;
				var decodeHdr = Vector4.zero;

				if (camera != null
					&& camera.cameraType != CameraType.Preview
					&& !isOffscreenDepth
					&& VpeInsertSkyAverage.SupportsComputeSkyAverage()
					&& EnsureComputeShader()) {
					defaultCube = ReflectionProbe.defaultTexture;
					if (defaultCube != null && defaultCube.dimension == TextureDimension.Cube && EnsureTexture()) {
						decodeHdr = ReflectionProbe.defaultTextureHDRDecodeValues;
						valid = true;
					}
				}

				using var builder = renderGraph.AddUnsafePass<ComputePassData>("VPE Insert Sky Average", out var passData);
				builder.AllowGlobalStateModification(true);
				builder.AllowPassCulling(false);
				// URP uploads all visible additional lights, but _AdditionalLightsCount.x only
				// holds the forward per-object limit. Wide plastics can span more lamps than that.
				var lights = frameData.Get<UniversalLightData>();
				passData.AdditionalLightCount = lights.additionalLightsCount;
				passData.HasMaskedLights = false;
				var renderingMode = frameData.Get<UniversalRenderingData>().renderingMode;
				// The clustered modes have their own per-pixel lists.
				passData.HasLamps = lights.additionalLightsCount > 0 && renderingMode is RenderingMode.Forward or RenderingMode.Deferred;
				if (passData.HasLamps) {
					passData.Lamps.Update(lights);
				}
				if (renderingMode == RenderingMode.Forward) {
					// Match URP's additional-light order. Layers the camera cannot see
					// cannot contain the sampled surface, so ignore those restrictions.
					var visibleLayers = camera.cullingMask;
					for (var i = 0; i < lights.additionalLightsCount; i++) {
						var index = lights.mainLightIndex >= 0 && i >= lights.mainLightIndex ? i + 1 : i;
						var light = lights.visibleLights[index].light;
						var excluded = light ? visibleLayers & ~light.cullingMask : 0;
						passData.Exclusions[i / 4][i % 4] = System.BitConverter.Int32BitsToSingle(excluded);
						passData.HasMaskedLights |= excluded != 0;
					}
				}
				passData.Valid = valid;
				passData.Shader = _shader;
				passData.Kernel = _cubeKernel;
				passData.DefaultCube = defaultCube;
				passData.DecodeHdr = decodeHdr;
				passData.Target = _skyAverageTex;

				builder.SetRenderFunc(static (ComputePassData data, UnsafeGraphContext ctx) => {
					var cmd = ctx.cmd;
					cmd.SetGlobalVector(TransmissionLights, new Vector4(data.AdditionalLightCount, data.HasMaskedLights ? 1f : 0f, 0f, 0f));
					if (data.HasLamps) {
						cmd.SetGlobalVectorArray(Lamps, data.Lamps.Lamps);
						cmd.SetGlobalVector(LampSliceLayout, data.Lamps.Layout);
						cmd.SetGlobalVectorArray(LampSliceMasks, data.Lamps.Masks);
					}
					if (data.HasMaskedLights) {
						cmd.SetGlobalVectorArray(ExcludedLayers, data.Exclusions);
					}
					if (!data.Valid || data.Target == null) {
						cmd.SetGlobalFloat(VpeInsertSkyAverage.SkyAverageValidPropertyId, 0f);
						cmd.SetGlobalFloat(VpeInsertSkyAverage.SkyAveragePropertyId, 0f);
						return;
					}
					cmd.SetComputeTextureParam(data.Shader, data.Kernel, VpeInsertSkyAverage.SkyCubePropertyId, data.DefaultCube);
					cmd.SetComputeVectorParam(data.Shader, VpeInsertSkyAverage.SkyDecodeHdrPropertyId, data.DecodeHdr);
					cmd.SetComputeTextureParam(data.Shader, data.Kernel, VpeInsertSkyAverage.SkyAverageTexOutPropertyId, data.Target);
					cmd.DispatchCompute(data.Shader, data.Kernel, 1, 1, 1);
					cmd.SetGlobalTexture(VpeInsertSkyAverage.SkyAverageTexPropertyId, data.Target);
					cmd.SetGlobalFloat(VpeInsertSkyAverage.SkyAverageValidPropertyId, 1f);
					cmd.SetGlobalFloat(VpeInsertSkyAverage.SkyAveragePropertyId, 0f);
				});
			}

			public override void OnCameraCleanup(CommandBuffer cmd)
			{
				if (_lastRecordedRenderer != null) {
					EnqueuedRenderers.Remove(_lastRecordedRenderer);
					_lastRecordedRenderer = null;
				}
			}
		}

		private sealed class ResetSkyAveragePass : ScriptableRenderPass
		{
			public ResetSkyAveragePass()
			{
				renderPassEvent = RenderPassEvent.AfterRendering;
				requiresIntermediateTexture = false;
			}

			public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
			{
				using var builder = renderGraph.AddUnsafePass<ResetPassData>("VPE Insert Sky Average Reset", out _);
				builder.AllowGlobalStateModification(true);
				builder.AllowPassCulling(false);
				builder.SetRenderFunc(static (ResetPassData _, UnsafeGraphContext ctx) => {
					ctx.cmd.SetGlobalVector(TransmissionLights, Vector4.zero);
					ctx.cmd.SetGlobalFloat(VpeInsertSkyAverage.SkyAverageValidPropertyId, 0f);
				});
			}
		}

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		public static void Register()
		{
			if (!_registered) {
				_registered = true;
				_computePass ??= new ComputeSkyAveragePass();
				_resetPass ??= new ResetSkyAveragePass();
				RenderPipelineManager.beginCameraRendering -= BeginCameraRendering;
				RenderPipelineManager.beginCameraRendering += BeginCameraRendering;
				RenderPipelineManager.activeRenderPipelineCreated -= OnRenderPipelineChanged;
				RenderPipelineManager.activeRenderPipelineCreated += OnRenderPipelineChanged;
				RenderPipelineManager.activeRenderPipelineTypeChanged -= OnRenderPipelineChanged;
				RenderPipelineManager.activeRenderPipelineTypeChanged += OnRenderPipelineChanged;
#if UNITY_EDITOR
				// In the Editor, Application.quitting also fires on Play Mode exit; use EditorApplication.quitting
				// for full teardown so Scene View cover refraction and sky hoisting stay active when domain reload is off.
				UnityEditor.EditorApplication.playModeStateChanged -= OnEditorPlayModeChanged;
				UnityEditor.EditorApplication.playModeStateChanged += OnEditorPlayModeChanged;
				UnityEditor.EditorApplication.quitting -= Dispose;
				UnityEditor.EditorApplication.quitting += Dispose;
				UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= Dispose;
				UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += Dispose;
#else
				Application.quitting -= Dispose;
				Application.quitting += Dispose;
#endif
			}
			SyncPipelineState();
			Shader.SetGlobalFloat(SceneColorAvailable, 0f);
		}

#if UNITY_EDITOR
		private static void OnEditorPlayModeChanged(UnityEditor.PlayModeStateChange state)
		{
			if (state == UnityEditor.PlayModeStateChange.ExitingPlayMode) {
				// Keep camera callbacks registered so Scene View refraction and sky hoisting stay active when domain reload is disabled.
				ResetTransientState();
			}
		}
#endif

		private static void OnRenderPipelineChanged()
		{
			SyncPipelineState();
		}

		private static void SyncPipelineState()
		{
			EnqueuedRenderers.Clear();
			if (GraphicsSettings.currentRenderPipeline is not UniversalRenderPipelineAsset) {
				ReleaseTexture();
			}
		}

		private static void ResetTransientState()
		{
			EnqueuedRenderers.Clear();
			ReleaseTexture();
			VpeInsertSkyAverage.ResetGlobals();
		}

		private static void BeginCameraRendering(ScriptableRenderContext context, Camera camera)
		{
			var pipeline = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
			var available = false;
			if (pipeline != null) {
				var color = pipeline.supportsCameraOpaqueTexture;
				var depth = pipeline.supportsCameraDepthTexture;
				var renderer = pipeline.scriptableRenderer;
				if ((camera.cameraType is CameraType.Game or CameraType.VR) && camera.TryGetComponent<UniversalAdditionalCameraData>(out var data)) {
					renderer = data.scriptableRenderer;
					color = data.requiresColorTexture;
					depth = data.requiresDepthTexture;
					// Overlay cameras do not produce their own opaque-color copy.
					color &= data.renderType == CameraRenderType.Base;
				}
				// Depth requested by the camera may only be copied after transparents.
				// Match the selected renderer through URP's public lists; camera renderer
				// indices are internal, and the default need not be the first renderer.
				var renderers = pipeline.renderers;
				var settings = pipeline.rendererDataList;
				for (var i = 0; i < renderers.Length && i < settings.Length; i++) {
					if (renderers[i] != renderer) { continue; }
					available = color && depth && settings[i] is UniversalRendererData universal
						&& universal.copyDepthMode != CopyDepthMode.AfterTransparents;
					break;
				}
				if (renderer != null && EnqueuedRenderers.Add(renderer)) {
					renderer.EnqueuePass(_computePass);
					renderer.EnqueuePass(_resetPass);
				}
			}
			Shader.SetGlobalFloat(SceneColorAvailable, available ? 1f : 0f);
		}

		private static bool EnsureComputeShader()
		{
			if (_shader != null && _cubeKernel >= 0) {
				return true;
			}
			if (_shaderLoadAttempted) {
				return false;
			}
			_shaderLoadAttempted = true;
			_shader = Resources.Load<ComputeShader>(VpeInsertSkyAverage.ComputeShaderResourceName);
			if (_shader == null) {
				return false;
			}
			_cubeKernel = _shader.FindKernel(VpeInsertSkyAverage.CubeKernelName);
			return _cubeKernel >= 0;
		}

		private static bool EnsureTexture()
		{
			if (_skyAverageTex == null) {
				_skyAverageTex = VpeInsertSkyAverage.CreateSkyAverageTexture("VPE Insert Sky Average (URP)");
				return _skyAverageTex != null;
			}
			if (_skyAverageTex.IsCreated()) {
				return true;
			}
			if (_skyAverageTex.Create()) {
				return true;
			}
			ReleaseTexture();
			return false;
		}

		private static void ReleaseTexture()
		{
			if (_skyAverageTex == null) {
				return;
			}
			Shader.SetGlobalFloat(VpeInsertSkyAverage.SkyAverageValidPropertyId, 0f);
			_skyAverageTex.Release();
			if (Application.isPlaying) {
				Object.Destroy(_skyAverageTex);
			} else {
				Object.DestroyImmediate(_skyAverageTex);
			}
			_skyAverageTex = null;
		}

		private static void Dispose()
		{
			RenderPipelineManager.beginCameraRendering -= BeginCameraRendering;
			RenderPipelineManager.activeRenderPipelineCreated -= OnRenderPipelineChanged;
			RenderPipelineManager.activeRenderPipelineTypeChanged -= OnRenderPipelineChanged;
#if UNITY_EDITOR
			UnityEditor.EditorApplication.playModeStateChanged -= OnEditorPlayModeChanged;
			UnityEditor.EditorApplication.quitting -= Dispose;
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= Dispose;
#else
			Application.quitting -= Dispose;
#endif
			_registered = false;
			ResetTransientState();
			_shader = null;
			_cubeKernel = -1;
			_shaderLoadAttempted = false;
			Shader.SetGlobalFloat(SceneColorAvailable, 0f);
		}
	}
}

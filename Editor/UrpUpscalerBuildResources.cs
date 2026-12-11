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

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.Compilation;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace VisualPinball.Unity.Urp
{
	/// <summary>
	/// Keeps STP's runtime resources and inactive Surface Cache GI features (kept inactive in Edit Mode so
	/// URP's zero-GI pass does not black out Scene/Game view ambient lighting) alive for player builds.
	/// </summary>
	public sealed class UrpUpscalerBuildResources : IPreprocessBuildWithReport, IPostprocessBuildWithReport
	{
		// After CorePreprocessBuild (+50), before URPPreprocessBuild (+100) and ShaderBuildPreprocessor (0).
		public int callbackOrder => int.MinValue + 75;
		private static UniversalRenderPipelineAsset _retentionAsset;
		private static List<RenderPipelineAsset> _buildAssets;
		private static readonly List<ScriptableRendererFeature> ActivatedFeatures = new();

		public void OnPreprocessBuild(BuildReport report)
		{
			Cleanup();
			var assets = CoreBuildData.instance.renderPipelineAssets;
			UniversalRenderPipelineAsset source = null;
			var hasStp = false;
			var target = report != null ? report.summary.platform : EditorUserBuildSettings.activeBuildTarget;
			var surfaceCacheSupported = IsSurfaceCacheSupportedForBuildTarget(target);
			foreach (var asset in assets) {
				if (asset is not UniversalRenderPipelineAsset urp) {
					continue;
				}
				if (urp.isStpUsed) {
					hasStp = true;
				}
				source ??= urp;
				if (!surfaceCacheSupported) {
					continue;
				}
				foreach (var renderer in urp.rendererDataList) {
					if (renderer == null) {
						continue;
					}
					foreach (var feature in renderer.rendererFeatures) {
						if (feature is SurfaceCacheGIRendererFeature && !feature.isActive) {
							feature.SetActive(true);
							ActivatedFeatures.Add(feature);
						}
					}
				}
			}
			if (source != null && !hasStp) {
				// Only the transient build-data list changes. Project assets and quality tiers stay untouched.
				_retentionAsset = UnityEngine.Object.Instantiate(source);
				_retentionAsset.name = "URP runtime STP resource retention";
				_retentionAsset.hideFlags = HideFlags.HideAndDontSave;
				// URP 17.7's isStpUsed inspects the serialized m_UpscalerPriority list.
				var serialized = new SerializedObject(_retentionAsset);
				var scalingMode = serialized.FindProperty("m_ScalingMode");
				if (scalingMode != null) {
					scalingMode.enumValueIndex = 1; // ScalingMode.Upscaling
				}
				var priority = serialized.FindProperty("m_UpscalerPriority");
				if (priority != null) {
					priority.arraySize = 1;
					var entry = priority.GetArrayElementAtIndex(0);
					entry.FindPropertyRelative("upscalerId").stringValue = STPIUpscaler.registeredId;
					entry.FindPropertyRelative("upscalerName").stringValue = STPIUpscaler.registeredName;
				}
				serialized.ApplyModifiedPropertiesWithoutUndo();
				_buildAssets = assets;
				assets.Add(_retentionAsset);
			}
			if (_retentionAsset != null || ActivatedFeatures.Count > 0) {
				EditorApplication.update += CleanupAfterBuild;
				AssemblyReloadEvents.beforeAssemblyReload += Cleanup;
			}
		}

		public void OnPostprocessBuild(BuildReport report) => Cleanup();

		private static bool IsSurfaceCacheSupportedForBuildTarget(BuildTarget target)
		{
			if (target != EditorUserBuildSettings.activeBuildTarget) {
				return false;
			}
			foreach (var assembly in CompilationPipeline.GetAssemblies(AssembliesType.Player)) {
				if (assembly.name == "Unity.RenderPipelines.Universal.Runtime") {
					return Array.IndexOf(assembly.defines, "SURFACE_CACHE_SUPPORTED") >= 0;
				}
			}
			return false;
		}

		private static void CleanupAfterBuild()
		{
			// Postprocess callbacks may be skipped on failure/cancellation.
			if (!BuildPipeline.isBuildingPlayer) Cleanup();
		}

		private static void Cleanup()
		{
			EditorApplication.update -= CleanupAfterBuild;
			AssemblyReloadEvents.beforeAssemblyReload -= Cleanup;
			for (var i = ActivatedFeatures.Count - 1; i >= 0; i--) {
				var feature = ActivatedFeatures[i];
				if (feature != null) {
					feature.SetActive(false);
					feature.Create();
				}
			}
			ActivatedFeatures.Clear();
			if (_buildAssets != null && _retentionAsset != null) _buildAssets.Remove(_retentionAsset);
			_buildAssets = null;
			if (_retentionAsset != null) UnityEngine.Object.DestroyImmediate(_retentionAsset);
			_retentionAsset = null;
		}
	}

	/// <summary>
	/// Keeps both SSR-on and SSR-off shader variants in builds where URP 17.7's <c>ShaderBuildPreprocessor</c>
	/// and <c>ShaderScriptableStripper</c> would otherwise strip one side (SSR-off when every renderer has SSR
	/// active on PC/Balanced, or SSR-on when SSR starts inactive on Low), so VPE can toggle SSR freely at runtime.
	/// </summary>
	public sealed class UrpSsrBuildRetention : IPreprocessBuildWithContext
	{
		// Same interface as URP's ShaderBuildPreprocessor (order 0), so order 1 is guaranteed to run strictly after it.
		public int callbackOrder => 1;

		public void OnPreprocessBuild(BuildCallbackContext ctx) => UrpSsrShaderRetention.RetainSsrVariants();
	}

	/// <summary>
	/// Runs strictly after URP's <c>UpdateShaderPrefilteringDataBeforeBuild</c> (order -100) and before
	/// <c>ShaderScriptableStripper</c> (order 0) during shader processing so both prefiltering and
	/// <c>ShaderBuildPreprocessor.s_SupportedFeaturesList</c> retain both SSR states across tiers.
	/// </summary>
	public sealed class UrpSsrShaderRetention : IPreprocessShaders
	{
		private const int PrefilteringModeSelect = 1;

		private IList _patchedList;
		private int _patchedCount = -1;

		public int callbackOrder => -50;

		public void OnProcessShader(Shader shader, ShaderSnippetData snippet, IList<ShaderCompilerData> data)
		{
			RetainScriptableStripperSsrBoth(ref _patchedList, ref _patchedCount);
		}

		internal static void RetainSsrVariants()
		{
			RetainPrefilteringSsrBoth();
			IList list = null;
			var count = -1;
			RetainScriptableStripperSsrBoth(ref list, ref count);
		}

		private static HashSet<UniversalRenderPipelineAsset> CollectProjectUrpAssets()
		{
			var assets = new HashSet<UniversalRenderPipelineAsset>();
			if (GraphicsSettings.defaultRenderPipeline is UniversalRenderPipelineAsset def) {
				assets.Add(def);
			}
			if (GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset cur) {
				assets.Add(cur);
			}
			for (var i = 0; i < QualitySettings.names.Length; i++) {
				if (QualitySettings.GetRenderPipelineAssetAt(i) is UniversalRenderPipelineAsset tier) {
					assets.Add(tier);
				}
			}
			return assets;
		}

		private static bool HasSsrFeature(UniversalRenderPipelineAsset urpAsset, bool requireActive)
		{
			foreach (var renderer in urpAsset.rendererDataList) {
				if (renderer == null) {
					continue;
				}
				foreach (var feature in renderer.rendererFeatures) {
					if (feature is ScreenSpaceReflectionRendererFeature && (!requireActive || feature.isActive)) {
						return true;
					}
				}
			}
			return false;
		}

		private static void RetainPrefilteringSsrBoth()
		{
			var assets = CollectProjectUrpAssets();
			var anyActiveSsr = false;
			foreach (var urpAsset in assets) {
				if (urpAsset != null && HasSsrFeature(urpAsset, requireActive: true)) {
					anyActiveSsr = true;
					break;
				}
			}
			if (!anyActiveSsr) {
				return;
			}
			foreach (var urpAsset in assets) {
				if (urpAsset == null || !HasSsrFeature(urpAsset, requireActive: false)) {
					continue;
				}
				var serialized = new SerializedObject(urpAsset);
				var prop = serialized.FindProperty("m_PrefilteringModeScreenSpaceReflection");
				if (prop == null || prop.intValue == PrefilteringModeSelect) {
					continue;
				}
				prop.intValue = PrefilteringModeSelect;
				serialized.ApplyModifiedPropertiesWithoutUndo();
				if (!AssetDatabase.IsAssetImportWorkerProcess()) {
					EditorUtility.SetDirty(urpAsset);
					AssetDatabase.SaveAssetIfDirty(urpAsset);
				}
			}
		}

		private static void RetainScriptableStripperSsrBoth(ref IList patchedList, ref int patchedCount)
		{
			var preprocessorType = Type.GetType("UnityEditor.Rendering.Universal.ShaderBuildPreprocessor, Unity.RenderPipelines.Universal.Editor");
			var featuresType = Type.GetType("UnityEditor.Rendering.Universal.ShaderFeatures, Unity.RenderPipelines.Universal.Editor");
			if (preprocessorType == null || featuresType == null) {
				return;
			}
			var field = preprocessorType.GetField("s_SupportedFeaturesList", BindingFlags.Static | BindingFlags.NonPublic);
			if (field?.GetValue(null) is not IList list || list.Count == 0) {
				return;
			}
			if (ReferenceEquals(list, patchedList) && list.Count == patchedCount) {
				return;
			}
			if (!Enum.TryParse(featuresType, "ScreenSpaceReflection", out var ssrFlagObj)) {
				return;
			}
			var ssrFlag = Convert.ToInt64(ssrFlagObj);
			var existing = new HashSet<long>();
			var hasAnySsrEntry = false;
			for (var i = 0; i < list.Count; i++) {
				var value = Convert.ToInt64(list[i]);
				existing.Add(value);
				if ((value & ssrFlag) != 0) {
					hasAnySsrEntry = true;
				}
			}
			if (!hasAnySsrEntry) {
				patchedList = list;
				patchedCount = list.Count;
				return;
			}
			var count = list.Count;
			for (var i = 0; i < count; i++) {
				var value = Convert.ToInt64(list[i]);
				var withoutSsr = value & ~ssrFlag;
				if (existing.Add(withoutSsr)) {
					list.Add(Enum.ToObject(featuresType, withoutSsr));
				}
				var withSsr = value | ssrFlag;
				if (existing.Add(withSsr)) {
					list.Add(Enum.ToObject(featuresType, withSsr));
				}
			}
			patchedList = list;
			patchedCount = list.Count;
		}
	}
}

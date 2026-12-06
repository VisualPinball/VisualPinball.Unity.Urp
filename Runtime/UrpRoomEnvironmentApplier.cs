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

using UnityEngine;
using UnityEngine.Rendering;
using VisualPinball.Unity;

namespace VisualPinball.Unity.Urp
{
	/// <summary>
	/// Sets up a room's environment under URP: a skybox of the room's sky, the ambient light computed from it,
	/// the sky as the default reflection, and the room's fog. Keeps what it replaces in the render settings and
	/// puts it back.
	/// </summary>
	public sealed class UrpRoomEnvironmentApplier : IVpeRoomEnvironmentApplier
	{
		private const string SkyboxShader = "Skybox/Cubemap";
		private static readonly int TexId = Shader.PropertyToID("_Tex");
		private static readonly int ExposureId = Shader.PropertyToID("_Exposure");
		private static readonly int RotationId = Shader.PropertyToID("_Rotation");

		private static UrpRoomEnvironmentApplier _instance;

		private RenderSettingsState _saved;
		private bool _applied;
		private Material _skybox;
		// the sky's cubemap turned with the room, as URP samples the default reflection in world space
		private RenderTexture _reflection;
		private Texture _reflectionSource;
		private float _reflectionYaw;

		/// <summary>Whether a room's environment is in place, which then decides the sky alone.</summary>
		internal static bool IsActive => _instance != null && _instance._applied;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		private static void Register()
		{
			_instance?.Restore();
			_instance = new UrpRoomEnvironmentApplier();
			VpeRoomEnvironment.Register(_instance);
#if UNITY_EDITOR
			UnityEditor.EditorApplication.playModeStateChanged -= OnEditorPlayModeChanged;
			UnityEditor.EditorApplication.playModeStateChanged += OnEditorPlayModeChanged;
#endif
		}

#if UNITY_EDITOR
		private static void OnEditorPlayModeChanged(UnityEditor.PlayModeStateChange state)
		{
			if (state == UnityEditor.PlayModeStateChange.ExitingPlayMode) {
				VpeRoomEnvironment.Restore();
			}
		}
#endif

		/// <summary>
		/// The linear multiplier on a sky texel of 1 for a sky of <paramref name="exposureEv"/> stops: what HDRP
		/// shows at the reference exposure, mapped as everything else into URP's unitless lighting.
		/// </summary>
		internal static float SkyScale(float exposureEv) => Mathf.Pow(2f, exposureEv) * UrpPhysicalUnits.ExposureScale;

		public void Apply(VpeRoomEnvironmentFrame frame)
		{
			if (!_applied) {
				_saved = RenderSettingsState.Capture();
				_applied = true;
			}
			if (_skybox == null) {
				_skybox = CreateSkybox();
			}

			var sky = frame.Sky;
			var scale = SkyScale(sky.ExposureEv);
			if (_skybox != null) {
				_skybox.SetTexture(TexId, sky.Cubemap);
				// the shader declares its exposure as a gamma value and gets it linear in a linear project
				_skybox.SetFloat(ExposureId, Mathf.LinearToGammaSpace(scale));
				// the skybox shader turns the other way round than a transform turns
				_skybox.SetFloat(RotationId, Mathf.Repeat(-sky.Rotation, 360f));
				RenderSettings.skybox = _skybox;
			}
			RenderSettings.ambientMode = AmbientMode.Skybox;
			// the skybox-derived reflection doesn't reach the materials at runtime, so the cubemap is set directly
			if (sky.Cubemap != null && sky.Cubemap.dimension == TextureDimension.Cube) {
				RenderSettings.defaultReflectionMode = DefaultReflectionMode.Custom;
				RenderSettings.customReflectionTexture = Reflection(sky.Cubemap, sky.Rotation);
				RenderSettings.reflectionIntensity = scale;
			}

			var fog = frame.Fog;
			RenderSettings.fog = fog.Enabled;
			if (fog.Enabled) {
				RenderSettings.fogColor = fog.Color;
				if (fog.Density > 0f) {
					RenderSettings.fogMode = FogMode.ExponentialSquared;
					RenderSettings.fogDensity = fog.Density;
				} else {
					RenderSettings.fogMode = FogMode.Linear;
					RenderSettings.fogStartDistance = fog.Start;
					RenderSettings.fogEndDistance = fog.End;
				}
			}
			UrpEnvironmentApplier.RefreshAmbient();
		}

		public void Restore()
		{
			if (!_applied) {
				return;
			}
			_applied = false;
			_saved.Restore();
			_saved = default;
			ReleaseReflection();
			if (_skybox != null) {
				if (Application.isPlaying) {
					Object.Destroy(_skybox);
				} else {
					Object.DestroyImmediate(_skybox);
				}
				_skybox = null;
			}
			UrpEnvironmentApplier.RoomChanged();
		}

		// a probe's texels are radiance, like the sky's: URP sees them through the reference exposure
		public ReflectionProbe AddReflectionProbe(Transform node, in VpeRoomReflectionProbe spec)
		{
			var exposed = spec;
			exposed.Intensity *= UrpPhysicalUnits.ExposureScale;
			return VpeRoomEnvironment.AddBuiltInProbe(node, exposed);
		}

		// The sky's cubemap, turned like the sky when the room is turned. Made again only when either changes.
		private Texture Reflection(Texture cubemap, float rotation)
		{
			var yaw = Mathf.Repeat(rotation, 360f);
			if (Mathf.Min(yaw, 360f - yaw) < 0.01f) {
				ReleaseReflection();
				return cubemap;
			}
			if (_reflection != null && _reflectionSource == cubemap && Mathf.Abs(Mathf.DeltaAngle(_reflectionYaw, yaw)) < 0.01f) {
				return _reflection;
			}
			ReleaseReflection();
			if (!VpeCubemapRotation.IsSupported) {
				Debug.LogWarning("[VPE] Cubemaps can't be turned on this GPU: the room's reflections keep its exported heading.");
				return cubemap;
			}
			// URP's default reflection needs no more than this; it keeps a turn cheap
			_reflection = VpeCubemapRotation.Rotate(cubemap, Quaternion.Euler(0f, yaw, 0f), 512, "VPE Room Reflection");
			_reflectionSource = cubemap;
			_reflectionYaw = yaw;
			return _reflection;
		}

		private void ReleaseReflection()
		{
			if (_reflection != null) {
				if (RenderSettings.customReflectionTexture == _reflection) {
					RenderSettings.customReflectionTexture = null;
				}
				if (Application.isPlaying) {
					Object.Destroy(_reflection);
				} else {
					Object.DestroyImmediate(_reflection);
				}
			}
			_reflection = null;
			_reflectionSource = null;
		}

		// A copy of the scene's skybox when it is a cubemap skybox, which the build is known to have; the shader
		// by its name otherwise.
		private static Material CreateSkybox()
		{
			var scene = RenderSettings.skybox;
			Material material = null;
			if (scene != null && scene.shader != null && scene.shader.name == SkyboxShader) {
				material = new Material(scene);
			} else {
				var shader = Shader.Find(SkyboxShader);
				if (shader != null) {
					material = new Material(shader);
				}
			}
			if (material == null) {
				Debug.LogWarning($"[VPE] The {SkyboxShader} shader isn't in this build, a room's sky can't show.");
				return null;
			}
			material.name = "VPE Room Sky";
			material.hideFlags = HideFlags.HideAndDontSave;
			return material;
		}

		private struct RenderSettingsState
		{
			private Material _skybox;
			private AmbientMode _ambientMode;
			private DefaultReflectionMode _reflectionMode;
			private Texture _customReflection;
			private float _reflectionIntensity;
			private bool _fog;
			private Color _fogColor;
			private FogMode _fogMode;
			private float _fogDensity;
			private float _fogStart;
			private float _fogEnd;

			public static RenderSettingsState Capture() => new() {
				_skybox = RenderSettings.skybox,
				_ambientMode = RenderSettings.ambientMode,
				_reflectionMode = RenderSettings.defaultReflectionMode,
				_customReflection = RenderSettings.customReflectionTexture,
				_reflectionIntensity = RenderSettings.reflectionIntensity,
				_fog = RenderSettings.fog,
				_fogColor = RenderSettings.fogColor,
				_fogMode = RenderSettings.fogMode,
				_fogDensity = RenderSettings.fogDensity,
				_fogStart = RenderSettings.fogStartDistance,
				_fogEnd = RenderSettings.fogEndDistance,
			};

			public void Restore()
			{
				RenderSettings.skybox = _skybox;
				RenderSettings.ambientMode = _ambientMode;
				RenderSettings.defaultReflectionMode = _reflectionMode;
				RenderSettings.customReflectionTexture = _customReflection;
				RenderSettings.reflectionIntensity = _reflectionIntensity;
				RenderSettings.fog = _fog;
				RenderSettings.fogColor = _fogColor;
				RenderSettings.fogMode = _fogMode;
				RenderSettings.fogDensity = _fogDensity;
				RenderSettings.fogStartDistance = _fogStart;
				RenderSettings.fogEndDistance = _fogEnd;
			}
		}
	}
}

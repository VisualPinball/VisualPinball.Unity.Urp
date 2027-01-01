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
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using VisualPinball.Unity;
using Object = UnityEngine.Object;

namespace VisualPinball.Unity.Urp
{
	/// <summary>
	/// Sets up a room's environment under URP: a skybox of the room's sky, the ambient light computed from it,
	/// the sky as the default reflection, and the room's fog. With a backdrop, the skybox shows that one, and the
	/// ambient light is computed from the sky apart from it, as Unity only does it from the skybox. Keeps what it replaces in
	/// the render settings and puts it back.
	/// </summary>
	public sealed class UrpRoomEnvironmentApplier : IVpeRoomEnvironmentApplier, IVpeRoomLightmapAdapter
	{
		private const string LightmapScaleShader = "Shaders/VpeUrpLightmapScale";
		private const string SkyboxTemplate = "Materials/VpeUrpRoomSkyTemplate";
		private static readonly int ScaleId = Shader.PropertyToID("_Scale");
		private static readonly int LodId = Shader.PropertyToID("_Lod");
		private static Material _lightmapScale;
		private const string SkyboxShader = "Skybox/Cubemap";
		private static readonly int TexId = Shader.PropertyToID("_Tex");
		private static readonly int ExposureId = Shader.PropertyToID("_Exposure");
		private static readonly int RotationId = Shader.PropertyToID("_Rotation");

		private static UrpRoomEnvironmentApplier _instance;

		private SkyState _savedSky;
		private FogState _savedFog;
		private bool _applied;
		// whether the sky is the room's: a room without one leaves the scene's and its environment intensity alone
		private bool _skyTaken;
		private Material _skybox;
		// the sky's cubemap turned with the room, as URP samples the default reflection in world space
		private RenderTexture _reflection;
		private Texture _reflectionSource;
		private float _reflectionYaw;
		private readonly VpeCubemapAmbient _ambient = new();

		/// <summary>Whether a room's sky is in place, which then decides the sky alone.</summary>
		internal static bool IsActive => _instance != null && _instance._skyTaken;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		private static void Register()
		{
			_instance?.Restore();
			_instance = new UrpRoomEnvironmentApplier();
			VpeRoomEnvironment.Register(_instance);
			VpeRoomEnvironment.RoomPlaced -= UrpGraphicsApplier.RoomPlaced;
			VpeRoomEnvironment.RoomPlaced += UrpGraphicsApplier.RoomPlaced;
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
			var sky = frame.Sky;
			var scale = SkyScale(sky.ExposureEv);
			// what can fail is made first, beside what is shown: the turned reflection. Nothing shown changes
			// before it is there.
			var cube = sky.Cubemap != null && sky.Cubemap.dimension == TextureDimension.Cube;
			RenderTexture made = null;
			var reflection = cube ? PrepareReflection(sky.Cubemap, sky.Rotation, out made) : null;
			var ambient = default(SphericalHarmonicsL2);
			bool hasBackdrop;
			try {
				hasBackdrop = sky.Backdrop != null && cube && _ambient.TryCompute(sky.Cubemap, sky.Rotation, scale * AmbientIntensity(), out ambient);
				if (sky.Backdrop != null && !hasBackdrop) {
					Debug.LogWarning("[VPE] The room's light can't be computed apart from what is seen: its sky shows instead of its backdrop.");
				}
				if (cube && _skybox == null) {
					_skybox = CreateSkybox();
				}
			} catch {
				DestroyObject(made);
				throw;
			}

			if (!_applied) {
				_savedFog = FogState.Capture();
				_applied = true;
			}
			if (cube && !_skyTaken) {
				_savedSky = SkyState.Capture();
				_skyTaken = true;
			}
			if (!cube) {
				ReleaseSky();
			} else if (_skybox != null) {
				_skybox.SetTexture(TexId, hasBackdrop ? sky.Backdrop : sky.Cubemap);
				// the shader declares its exposure as a gamma value and gets it linear in a linear project
				_skybox.SetFloat(ExposureId, Mathf.LinearToGammaSpace(hasBackdrop ? SkyScale(sky.ExposureEv + sky.BackdropExposureEv) : scale));
				// the skybox shader turns the other way round than a transform turns
				_skybox.SetFloat(RotationId, Mathf.Repeat(-(hasBackdrop ? sky.Rotation + sky.BackdropRotation : sky.Rotation), 360f));
				RenderSettings.skybox = _skybox;
			}
			if (hasBackdrop) {
				RenderSettings.ambientMode = AmbientMode.Custom;
				RenderSettings.ambientProbe = ambient;
			} else if (cube) {
				RenderSettings.ambientMode = AmbientMode.Skybox;
			}
			// the skybox-derived reflection doesn't reach the materials at runtime, so the cubemap is set directly
			if (cube) {
				RenderSettings.defaultReflectionMode = DefaultReflectionMode.Custom;
				RenderSettings.customReflectionTexture = reflection;
				RenderSettings.reflectionIntensity = scale;
				CommitReflection(reflection, made, sky.Cubemap, sky.Rotation);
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
			if (cube && !hasBackdrop) {
				UpdateAmbient(sky, scale, frame.Fading);
			}
		}

		// Unity takes milliseconds to compute the ambient light from the skybox, and some frames until it's there. While the
		// sky fades, it's the cubemap's as computed here, which only gets scaled; Unity's again when the fade is over.
		private void UpdateAmbient(in VpeRoomSky sky, float scale, bool fading)
		{
			if (fading && _ambient.TryCompute(sky.Cubemap, sky.Rotation, scale * AmbientIntensity(), out var ambient)) {
				RenderSettings.ambientProbe = ambient;
			} else {
				UrpEnvironmentApplier.RefreshAmbient();
			}
		}

		// Unity scales the ambient light it computes from the skybox by the scene's ambient intensity, a gamma value,
		// but takes a custom probe as it is
		private static float AmbientIntensity() => Mathf.GammaToLinearSpace(RenderSettings.ambientIntensity);

		public void Restore()
		{
			if (!_applied) {
				return;
			}
			_applied = false;
			_savedFog.Restore();
			ReleaseSky();
			if (_skybox != null) {
				if (Application.isPlaying) {
					Object.Destroy(_skybox);
				} else {
					Object.DestroyImmediate(_skybox);
				}
				_skybox = null;
			}
		}

		// The scene's sky, ambient light and reflections as they were before the room's, at the environment intensity
		// chosen meanwhile.
		private void ReleaseSky()
		{
			if (!_skyTaken) {
				return;
			}
			_skyTaken = false;
			_savedSky.Restore();
			_savedSky = default;
			ReleaseReflection();
			_ambient.Release();
			UrpEnvironmentApplier.RoomChanged();
		}

		// a probe's texels are radiance, like the sky's: URP sees them through the reference exposure
		public ReflectionProbe AddReflectionProbe(Transform node, in VpeRoomReflectionProbe spec)
		{
			var exposed = spec;
			exposed.Intensity *= UrpPhysicalUnits.ExposureScale;
			return VpeRoomEnvironment.AddBuiltInProbe(node, exposed);
		}

		// The sky's cubemap, turned like the sky when the room is turned: the turned copy shown while it still fits,
		// else a new one in <paramref name="made"/>, beside the shown one until CommitReflection.
		private Texture PrepareReflection(Texture cubemap, float rotation, out RenderTexture made)
		{
			made = null;
			var yaw = Mathf.Repeat(rotation, 360f);
			if (Mathf.Min(yaw, 360f - yaw) < 0.01f) {
				return cubemap;
			}
			if (_reflection != null && _reflectionSource == cubemap && Mathf.Abs(Mathf.DeltaAngle(_reflectionYaw, yaw)) < 0.01f) {
				return _reflection;
			}
			if (!VpeCubemapRotation.IsSupported) {
				Debug.LogWarning("[VPE] Cubemaps can't be turned on this GPU: the room's reflections keep its exported heading.");
				return cubemap;
			}
			// URP's default reflection needs no more than this; it keeps a turn cheap
			made = VpeCubemapRotation.Rotate(cubemap, Quaternion.Euler(0f, yaw, 0f), 512, "VPE Room Reflection");
			return made;
		}

		// The reflection now shown: the turned copy before goes unless it is still the one.
		private void CommitReflection(Texture shown, RenderTexture made, Texture cubemap, float rotation)
		{
			if (shown == _reflection) {
				return;
			}
			ReleaseReflection();
			if (made != null) {
				_reflection = made;
				_reflectionSource = cubemap;
				_reflectionYaw = Mathf.Repeat(rotation, 360f);
			}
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

		/// <summary>
		/// A room's lightmap holds HDRP's radiance before its exposure; URP has no exposure and reads lightmaps as
		/// they are (full HDR lightmaps have no decode multiplier), so they go through the same reference exposure
		/// as the sky and the probes. The copy is made on the GPU in a small float format, with the lightmap's mips.
		/// </summary>
		public Texture2D AdaptLightmap(Texture2D lightmap, long maxBytes)
		{
			var scale = UrpPhysicalUnits.ExposureScale;
			if (!lightmap || Mathf.Abs(scale - 1f) < 1e-4f) {
				return lightmap;
			}
			var format = LightmapFormat();
			var mips = System.Math.Max(1, lightmap.mipmapCount);
			long bytes = 0;
			for (var mip = 0; mip < mips; mip++) {
				bytes += (long)GraphicsFormatUtility.ComputeMipmapSize(System.Math.Max(1, lightmap.width >> mip), System.Math.Max(1, lightmap.height >> mip), format);
			}
			if (bytes > maxBytes) {
				throw new InvalidPackageException($"The room's lightmap '{lightmap.name}' takes {bytes >> 20} MiB under URP, more than the {maxBytes >> 20} MiB of lighting data left.");
			}
			var material = LightmapScaleMaterial();
			material.SetFloat(ScaleId, scale);
			Texture2D copy = null;
			try {
				copy = new Texture2D(lightmap.width, lightmap.height, format, mips, TextureCreationFlags.DontInitializePixels | (mips > 1 ? TextureCreationFlags.MipChain : TextureCreationFlags.None)) {
					name = lightmap.name + " (URP)",
					wrapMode = lightmap.wrapMode,
					filterMode = lightmap.filterMode,
					anisoLevel = lightmap.anisoLevel,
				};
				var onGpu = (SystemInfo.copyTextureSupport & CopyTextureSupport.RTToTexture) != 0;
				if (onGpu) {
					// the texture keeps no copy in memory
					copy.Apply(false, true);
				}
				// the mips as they were baked, whose borders between charts new ones would bleed over
				for (var mip = 0; mip < mips; mip++) {
					ScaleMip(lightmap, copy, mip, material, onGpu);
				}
				if (!onGpu) {
					copy.Apply(false, true);
				}
				return copy;
			} catch {
				DestroyObject(copy);
				throw;
			}
		}

		private static void ScaleMip(Texture2D lightmap, Texture2D copy, int mip, Material material, bool onGpu)
		{
			var target = new RenderTexture(new RenderTextureDescriptor(System.Math.Max(1, lightmap.width >> mip), System.Math.Max(1, lightmap.height >> mip), copy.graphicsFormat, 0) {
				sRGB = false,
			}) { name = copy.name };
			var previous = RenderTexture.active;
			try {
				if (!target.Create()) {
					throw new InvalidOperationException("The room's lightmap can't be converted for URP: no render target.");
				}
				material.SetFloat(LodId, mip);
				Graphics.Blit(lightmap, target, material, 0);
				if (onGpu) {
					Graphics.CopyTexture(target, 0, 0, copy, 0, mip);
					return;
				}
				var readback = AsyncGPUReadback.Request(target, 0);
				readback.WaitForCompletion();
				if (readback.hasError) {
					throw new InvalidOperationException("The room's lightmap can't be converted for URP: the GPU readback failed.");
				}
				copy.SetPixelData(readback.GetData<byte>(), mip);
			} finally {
				RenderTexture.active = previous;
				target.Release();
				DestroyObject(target);
			}
		}

		// HDR and four bytes a texel where the GPU renders to it (every desktop one), half floats otherwise
		private static GraphicsFormat LightmapFormat()
		{
			const GraphicsFormat packed = GraphicsFormat.B10G11R11_UFloatPack32;
			return SystemInfo.IsFormatSupported(packed, GraphicsFormatUsage.Render) && SystemInfo.IsFormatSupported(packed, GraphicsFormatUsage.Sample)
				? packed
				: GraphicsFormat.R16G16B16A16_SFloat;
		}

		private static Material LightmapScaleMaterial()
		{
			if (_lightmapScale) {
				return _lightmapScale;
			}
			var shader = Resources.Load<Shader>(LightmapScaleShader);
			if (!shader || !shader.isSupported) {
				throw new InvalidOperationException($"The room's lightmaps can't be converted for URP: the shader {LightmapScaleShader} is missing.");
			}
			_lightmapScale = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
			return _lightmapScale;
		}

		private static void DestroyObject(Object obj)
		{
			if (!obj) {
				return;
			}
			if (Application.isPlaying) {
				Object.Destroy(obj);
			} else {
				Object.DestroyImmediate(obj);
			}
		}

		// Of the template, which brings the shader into builds. Not of the scene's skybox: its tint isn't the room's.
		private static Material CreateSkybox()
		{
			var template = Resources.Load<Material>(SkyboxTemplate);
			Material material = null;
			if (template != null && template.shader != null && template.shader.name == SkyboxShader) {
				material = new Material(template);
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

		private struct SkyState
		{
			private Material _skybox;
			private AmbientMode _ambientMode;
			private SphericalHarmonicsL2 _ambientProbe;
			private DefaultReflectionMode _reflectionMode;
			private Texture _customReflection;
			private float _reflectionIntensity;

			public static SkyState Capture() => new() {
				_skybox = RenderSettings.skybox,
				_ambientMode = RenderSettings.ambientMode,
				_ambientProbe = RenderSettings.ambientProbe,
				_reflectionMode = RenderSettings.defaultReflectionMode,
				_customReflection = RenderSettings.customReflectionTexture,
				_reflectionIntensity = RenderSettings.reflectionIntensity,
			};

			public void Restore()
			{
				RenderSettings.skybox = _skybox;
				RenderSettings.ambientMode = _ambientMode;
				// the ambient light is recomputed from the sky a few frames later: until then, the one from before the room
				RenderSettings.ambientProbe = _ambientProbe;
				RenderSettings.defaultReflectionMode = _reflectionMode;
				RenderSettings.customReflectionTexture = _customReflection;
				RenderSettings.reflectionIntensity = _reflectionIntensity;
			}
		}

		private struct FogState
		{
			private bool _fog;
			private Color _fogColor;
			private FogMode _fogMode;
			private float _fogDensity;
			private float _fogStart;
			private float _fogEnd;

			public static FogState Capture() => new() {
				_fog = RenderSettings.fog,
				_fogColor = RenderSettings.fogColor,
				_fogMode = RenderSettings.fogMode,
				_fogDensity = RenderSettings.fogDensity,
				_fogStart = RenderSettings.fogStartDistance,
				_fogEnd = RenderSettings.fogEndDistance,
			};

			public void Restore()
			{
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

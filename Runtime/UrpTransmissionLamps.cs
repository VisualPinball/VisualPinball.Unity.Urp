// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace VisualPinball.Unity.Urp
{
	/// <summary>
	/// Hands the lamps to the translucent plastics' shader in a compact form, and tells it which of them can reach a
	/// point, so that it doesn't try every lamp of the table for every pixel. The ground plane is cut into slices along
	/// X and along Z, and each slice has one bit per lamp that reaches into it. Only lamps set in both of a point's
	/// slices matter to it. This may name lamps that don't reach the point, which the shader still rejects, but never
	/// leaves one out.
	/// </summary>
	internal sealed class UrpTransmissionLamps
	{
		// Must match VpeUrpTranslucent.shader.
		private const int SliceCount = 64;
		private const int MaxLamps = 256;
		private const int WordsPerSlice = MaxLamps / 32;

		/// <summary>
		/// Lamps reaching further than this, in meters, don't decide how wide the slices are: a room's light would make
		/// them too wide to tell a table's lamps apart.
		/// </summary>
		private const float LongRange = 1f;

		/// <summary>
		/// Three per lamp: position and 1 / range², direction and cone offset, color and cone scale.
		/// </summary>
		public readonly Vector4[] Lamps = new Vector4[3 * MaxLamps];

		/// <summary>
		/// All slices along X, then all slices along Z. The shader reads the bits of these numbers, not their values.
		/// </summary>
		public readonly Vector4[] Masks = new Vector4[2 * SliceCount * WordsPerSlice / 4];

		/// <summary>
		/// Where the slices start along X and Z, and how many of them there are per meter.
		/// </summary>
		public Vector4 Layout { get; private set; }

		private readonly Vector3[] _reach = new Vector3[MaxLamps]; // X, Z, range; no range for a light to leave out

		public void Update(UniversalLightData lights)
		{
			var count = Mathf.Min(lights.additionalLightsCount, MaxLamps);
			var min = new Vector2(float.MaxValue, float.MaxValue);
			var max = new Vector2(float.MinValue, float.MinValue);
			for (var i = 0; i < count; i++) {
				// the order in which URP uploads the additional lights
				var index = lights.mainLightIndex >= 0 && i >= lights.mainLightIndex ? i + 1 : i;
				if (lights.visibleLights.AsReadOnlySpan()[index].lightType == LightType.Directional) {
					_reach[i] = Vector3.zero;
					continue;
				}
				UnityEngine.Rendering.Universal.UniversalRenderPipeline.InitializeLightConstants_Common(lights.visibleLights, index,
					out var position, out var color, out var attenuation, out var direction, out _);
				Lamps[3 * i] = new Vector4(position.x, position.y, position.z, attenuation.x);
				Lamps[3 * i + 1] = new Vector4(direction.x, direction.y, direction.z, attenuation.w);
				Lamps[3 * i + 2] = new Vector4(color.x, color.y, color.z, attenuation.z);
				// URP's own limit, which is longer than the lamp's range if that is very short
				var range = 1f / Mathf.Sqrt(attenuation.x);
				var lamp = new Vector3(position.x, position.z, range * 1.001f + 1e-4f);
				_reach[i] = lamp;
				if (lamp.z < LongRange) {
					min = Vector2.Min(min, new Vector2(lamp.x - lamp.z, lamp.y - lamp.z));
					max = Vector2.Max(max, new Vector2(lamp.x + lamp.z, lamp.y + lamp.z));
				}
			}
			// Without a short lamp there is nothing to tell apart, and every point is in the first slice.
			Layout = min.x <= max.x
				? new Vector4(min.x, min.y, SliceCount / (max.x - min.x), SliceCount / (max.y - min.y))
				: Vector4.zero;

			Array.Clear(Masks, 0, Masks.Length);
			var bits = MemoryMarshal.Cast<Vector4, uint>(Masks.AsSpan());
			for (var i = 0; i < count; i++) {
				var lamp = _reach[i];
				if (lamp.z > 0f) {
					Mark(bits, 0, i, lamp.x, lamp.z, Layout.x, Layout.z);
					Mark(bits, SliceCount, i, lamp.y, lamp.z, Layout.y, Layout.w);
				}
			}
		}

		private static void Mark(Span<uint> bits, int firstSlice, int lamp, float position, float range, float start, float perMeter)
		{
			var first = Slice(position - range, start, perMeter);
			var last = Slice(position + range, start, perMeter);
			var bit = 1u << (lamp & 31);
			for (var slice = first; slice <= last; slice++) {
				bits[(firstSlice + slice) * WordsPerSlice + (lamp >> 5)] |= bit;
			}
		}

		/// <summary>
		/// The outermost slices also hold everything beyond them.
		/// </summary>
		private static int Slice(float position, float start, float perMeter)
			=> (int)Mathf.Clamp((position - start) * perMeter, 0f, SliceCount - 1);
	}
}

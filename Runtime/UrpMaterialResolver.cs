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
	// Turns portable VpeMaterialProfiles (from a .vpe package's materials.json) into live
	// URP/Lit materials in the Player, replacing the placeholder materials glTFast produces for
	// the stripped table.glb. This is the URP counterpart of HdrpMaterialResolver.
	//
	// First pass: handles the portable vpe.lit core (base color/map, metallic/smoothness,
	// HDRP-style mask map split into URP metallic-gloss + occlusion, normal map, emissive,
	// surface/blend state, double-sided). Shadergraph types (metal/rubber/dmd) and decals fall
	// back to a plain lit build from the profile's Lit data, or are left to glTFast when no Lit
	// data exists.
	public sealed class UrpMaterialResolver : IVpeMaterialResolver
	{
		private static Shader _litShader;
		private static Shader LitShader => _litShader ? _litShader : (_litShader = Shader.Find("Universal Render Pipeline/Lit"));
		private static Shader _translucentShader;
		private static Material _insertHybridTemplate;
		private static Material _insertCoverTemplate;
		private static Material InsertHybridTemplate => _insertHybridTemplate ? _insertHybridTemplate
			: (_insertHybridTemplate = Resources.Load<Material>("Materials/VpeUrpInsertHybridTemplate"));
		private static Material InsertCoverTemplate => _insertCoverTemplate ? _insertCoverTemplate
			: (_insertCoverTemplate = Resources.Load<Material>("Materials/VpeUrpInsertCoverTemplate"));
		private static Material _unlitTemplate;
		private static Material UnlitTemplate => _unlitTemplate ? _unlitTemplate
			: (_unlitTemplate = Resources.Load<Material>("Materials/VpeUrpUnlitTemplate"));

		private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
		private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
		private static readonly int MetallicId = Shader.PropertyToID("_Metallic");
		private static readonly int SmoothnessId = Shader.PropertyToID("_Smoothness");
		private static readonly int MetallicGlossMapId = Shader.PropertyToID("_MetallicGlossMap");
		private static readonly int OcclusionMapId = Shader.PropertyToID("_OcclusionMap");
		private static readonly int OcclusionStrengthId = Shader.PropertyToID("_OcclusionStrength");
		private static readonly int BumpMapId = Shader.PropertyToID("_BumpMap");
		private static readonly int BumpScaleId = Shader.PropertyToID("_BumpScale");
		private static readonly int EmissionColorId = Shader.PropertyToID("_EmissionColor");
		private static readonly int EmissionMapId = Shader.PropertyToID("_EmissionMap");
		private static readonly int SurfaceId = Shader.PropertyToID("_Surface");
		private static readonly int BlendId = Shader.PropertyToID("_Blend");
		private static readonly int AlphaClipId = Shader.PropertyToID("_AlphaClip");
		private static readonly int CutoffId = Shader.PropertyToID("_Cutoff");
		private static readonly int SrcBlendId = Shader.PropertyToID("_SrcBlend");
		private static readonly int DstBlendId = Shader.PropertyToID("_DstBlend");
		private static readonly int ZWriteId = Shader.PropertyToID("_ZWrite");
		private static readonly int CullId = Shader.PropertyToID("_Cull");
		private static readonly int PreserveSpecularId = Shader.PropertyToID("_BlendModePreserveSpecular");

		public bool Supports(string materialType)
		{
			return materialType switch {
				VpeMaterialTypes.Lit => true,
				VpeMaterialTypes.Insert => true,
				VpeMaterialTypes.InsertHybrid => InsertHybridTemplate,
				VpeMaterialTypes.InsertCover => InsertCoverTemplate,
				VpeMaterialTypes.Decal => true,
				VpeMaterialTypes.Metal => true,
				VpeMaterialTypes.Rubber => true,
				VpeMaterialTypes.FabricSilk => true,
				VpeMaterialTypes.Unlit => UnlitTemplate,
				_ => false,
			};
		}

		public Material CreateMaterial(VpeMaterialProfile profile, IVpeTextureProvider textures, Material importedMaterial)
		{
			if (profile == null) {
				return null;
			}

			if (profile.Type == VpeMaterialTypes.Insert) {
				return BuildInsert(profile, textures, importedMaterial);
			}
			if (profile.Type == VpeMaterialTypes.InsertHybrid) {
				return BuildInsertShader(profile.Name, profile.InsertHybrid, InsertHybridTemplate, textures);
			}
			if (profile.Type == VpeMaterialTypes.InsertCover) {
				return BuildInsertShader(profile.Name, profile.InsertCover, InsertCoverTemplate, textures);
			}
			if (profile.Type == VpeMaterialTypes.Decal) {
				return BuildDecal(profile, textures, importedMaterial);
			}
			if (profile.Type == VpeMaterialTypes.Unlit) {
				return BuildUnlit(profile.Name, profile.Unlit, textures, importedMaterial);
			}

			var lit = profile.Lit;
			if (lit == null && profile.Fabric != null) {
				lit = profile.Fabric.Lit;
			}
			if (lit == null) {
				// No portable lit data (e.g. shadergraph-only or decal); keep glTFast's material.
				return null;
			}

			return BuildLit(profile.Name, lit, textures, importedMaterial);
		}

		#region Decals

		// vpe.decal is authored as a decal *mesh* in VPE tables: dedicated geometry floating a
		// hair above the surface it decorates, with the albedo alpha controlling where the decal
		// applies. URP's decal system only handles projectors, so the URP realization renders the
		// same mesh with an alpha-blended lit overlay built from the decal inputs. In HDRP the
		// glb fallback for these meshes is a texture-free HDRP/Decal clone (invisible under URP),
		// which is why unsupported decals show nothing rather than something white.
		private static Material BuildDecal(VpeMaterialProfile profile, IVpeTextureProvider textures, Material imported)
		{
			var decal = profile.Decal;
			if (decal == null || !LitShader) {
				return null;
			}

			var material = new Material(LitShader) { name = profile.Name, enableInstancing = true };

			var baseColor = (Color)decal.BaseColor.Color;
			// HDRP's Decal Blend scales the whole decal's opacity; fold it into the base alpha.
			baseColor.a *= Mathf.Clamp01(decal.DecalBlend);
			material.SetColor(BaseColorId, baseColor);
			var baseTex = ResolveTexture(decal.BaseColor.Texture, textures, imported, "_BaseMap");
			if (baseTex) {
				material.SetTexture(BaseMapId, baseTex);
				ApplyScaleOffset(material, BaseMapId, decal.BaseColor.Texture);
			}

			material.SetFloat(MetallicId, decal.Metallic);
			material.SetFloat(SmoothnessId, decal.Smoothness);

			// Same HDRP mask map as BuildLit. With a mask, HDRP's decal ignores the metallic/smoothness/AO
			// scalars and remaps the channels instead; VPE decals carry no remaps, so they're identity.
			if (decal.AffectMask && decal.MaskMap != null && !string.IsNullOrWhiteSpace(decal.MaskMap.TextureId)
				&& decal.MaskPacking == VpeMaskPackings.HdrpMaskMap) {
				var mask = textures?.Get(decal.MaskMap.TextureId);
				if (mask) {
					ApplyMaskMap(material, mask, new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f), textures);
				}
			}

			var normalTex = decal.AffectNormal
				? ResolveTexture(decal.NormalMap?.TextureId, textures, imported, "_BumpMap")
				: null;
			if (normalTex) {
				material.SetTexture(BumpMapId, normalTex);
				material.SetFloat(BumpScaleId, decal.NormalMap.Strength);
				material.EnableKeyword("_NORMALMAP");
				ApplyScaleOffset(material, BumpMapId, decal.NormalMap.Offset, decal.NormalMap.Scale);
			}

			// Transparent alpha overlay: the base-map alpha decides where the decal applies.
			material.SetFloat(SurfaceId, 1f);
			material.SetFloat(AlphaClipId, 0f);
			material.DisableKeyword("_ALPHATEST_ON");
			material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
			material.EnableKeyword("_TRANSPARENT_RECEIVE_FOG");
			material.SetFloat(BlendId, 0f);
			material.SetFloat(SrcBlendId, (float)BlendMode.SrcAlpha);
			material.SetFloat(DstBlendId, (float)BlendMode.OneMinusSrcAlpha);
			material.SetFloat(ZWriteId, 0f);
			material.SetOverrideTag("RenderType", "Transparent");
			material.renderQueue = (int)RenderQueue.Transparent;
			material.globalIlluminationFlags = MaterialGlobalIlluminationFlags.EmissiveIsBlack;

			return material;
		}

		#endregion

		#region Inserts

		private static Material BuildInsertShader(string name, VpeInsertShaderProfile profile, Material template, IVpeTextureProvider textures)
		{
			if (profile == null || !template) { return null; }
			var material = new Material(template) { name = name, enableInstancing = profile.EnableInstancing,
				doubleSidedGI = profile.DoubleSidedGi };
			if (profile.RenderQueue >= 0) { material.renderQueue = profile.RenderQueue; }
			foreach (var property in profile.Properties ?? System.Array.Empty<VpeInsertShaderProperty>()) {
				if (property == null || string.IsNullOrEmpty(property.Name) || !material.HasProperty(property.Name)) { continue; }
				switch (property.Kind) {
					case "float": material.SetFloat(property.Name, property.FloatValue); break;
					case "integer": material.SetInteger(property.Name, property.IntValue); break;
					case "color": material.SetColor(property.Name, property.VectorValue); break;
					case "vector": material.SetVector(property.Name, property.VectorValue); break;
					case "texture":
						var reference = property.Texture;
						// Surface normals ship as linear RGB. URP unpacks those directly;
						// the optical normals and response maps remain unmodified data.
						material.SetTexture(property.Name, string.IsNullOrEmpty(reference?.TextureId) ? null : textures?.Get(reference.TextureId));
						if (reference != null) {
							material.SetTextureScale(property.Name, reference.Scale);
							material.SetTextureOffset(property.Name, reference.Offset);
						}
						break;
				}
			}
			if (material.HasProperty("_InsertUrpEmissionScale")) {
				material.SetFloat("_InsertUrpEmissionScale", UrpPhysicalUnits.EmissiveScale);
			}
			return material;
		}

		// URP has no translucency, diffusion profiles or refraction, so an insert cannot be lit
		// "through" its plastic the way HDRP does it. The approximation: the transmittance color
		// (the physical color of the insert plastic) becomes the visible body color, and the lamp
		// glow becomes emission that LightComponent drives with the lamp value at runtime — the
		// same seam that drives faux bulbs, via MaterialConverter.Get/SetEmissiveIntensity.
		//
		// Both parts stay in the transparent queue: LightComponent hides *opaque* emissive
		// renderers when the lamp is off (faux bulbs), while transparent ones only get their
		// emission zeroed and stay visible — which is exactly what an insert needs.

		// Opacity floors. Authored base alpha is ~0.1 (clear plastic relying on transmission for
		// its color); URP shows the color through the base map instead.
		private const float ReflectorOpacity = 0.9f;
		private const float LensOpacity = 0.4f;

		// Emission at full lamp intensity, in URP emission units (post-ReferenceEv100 scale).
		// Standard alpha blending scales emission by the body alpha. Kept low enough that the
		// tonemapper preserves the insert's chroma (over-driving it washes lit inserts to white).
		private const float ReflectorGlow = 4f;
		private const float LensGlow = 6f;

		private static Material BuildInsert(VpeMaterialProfile profile, IVpeTextureProvider textures, Material imported)
		{
			var insert = profile.Insert;
			var lit = insert?.Lit;
			if (lit == null) {
				return null;
			}

			var material = BuildLit(profile.Name, lit, textures, imported);
			if (!material) {
				return null;
			}

			var isReflector = insert.Part == VpeInsertParts.Reflector;

			// Color identity: a reflector's most saturated color is its transmittance tint (the
			// color it gives transmitted lamp light); a lens carries its color in the authored
			// base color — its transmittance is typically a generic hat value shared across colors.
			var tint = isReflector ? (Color)lit.TransmittanceColor : (Color)lit.BaseColor.Color;
			tint.a = 1f;
			var baseColor = (Color)lit.BaseColor.Color;
			var bodyColor = Color.Lerp(baseColor, tint, 0.85f);
			bodyColor.a = Mathf.Max(baseColor.a, isReflector ? ReflectorOpacity : LensOpacity);
			material.SetColor(BaseColorId, bodyColor);

			// The authored blend mode may be premultiply; URP/Lit expects the premultiply keyword
			// for that to look right, so force plain alpha blending — with the boosted opacity
			// above it reads much closer to the HDRP lens anyway.
			material.SetFloat(BlendId, 0f);
			material.SetFloat(PreserveSpecularId, 0f);
			material.SetFloat(SrcBlendId, (float)BlendMode.SrcAlpha);
			material.SetFloat(DstBlendId, (float)BlendMode.OneMinusSrcAlpha);
			material.DisableKeyword("_ALPHAPREMULTIPLY_ON");

			// Emission baseline: chroma from the tint, magnitude = full-lamp glow. LightComponent
			// reads this baseline at Awake, zeroes it, and scales it with the lamp value.
			var chroma = tint.maxColorComponent > 0f ? tint / tint.maxColorComponent : Color.white;
			chroma.a = 1f;
			material.SetColor(EmissionColorId, chroma * (isReflector ? ReflectorGlow : LensGlow));
			material.EnableKeyword("_EMISSION");
			material.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeDirectEmission | MaterialGlobalIlluminationFlags.RealtimeIndirectEmission;

			// Keep the lens above the reflector within the transparent queue.
			material.renderQueue = (int)RenderQueue.Transparent + lit.SortPriority;

			return material;
		}

		#endregion

		private static Shader SelectLitShader(VpeLitProfile lit, UrpProjectedMapping.Mode projection)
		{
			if (projection != UrpProjectedMapping.Mode.None) {
				return UrpProjectedMapping.Shader ? UrpProjectedMapping.Shader : LitShader;
			}

			// A printed plastic can transmit light through its opaque or cutout face.
			// Blended covers and lenses already let the geometry behind them show through.
			if (!lit.HasTransmission || lit.SurfaceType == VpeSurfaceTypes.Transparent || lit.Hdrp?.TransmissionMask == 0f) {
				return LitShader;
			}
			if (!_translucentShader) {
				_translucentShader = Resources.Load<Shader>("Shaders/VpeUrpTranslucent");
			}
			return _translucentShader && _translucentShader.isSupported ? _translucentShader : LitShader;
		}

		private static Material BuildLit(string name, VpeLitProfile lit, IVpeTextureProvider textures, Material imported)
		{
			if (lit == null || !LitShader) {
				return null;
			}

			var projection = UrpProjectedMapping.Of(lit);
			var shader = SelectLitShader(lit, projection);
			var material = new Material(shader) { name = name, enableInstancing = true };

			// --- base color + map ---
			material.SetColor(BaseColorId, (Color)lit.BaseColor.Color);
			var baseTex = ResolveTexture(lit.BaseColor.Texture, textures, imported, "_BaseMap");
			if (baseTex) {
				material.SetTexture(BaseMapId, baseTex);
				ApplyScaleOffset(material, BaseMapId, lit.BaseColor.Texture);
			}
			if (shader == _translucentShader) {
				ApplyTransmission(material, lit, textures);
			} else if (shader != LitShader) {
				// Every map follows the base map's tiling, also when there is no base map.
				UrpProjectedMapping.Apply(material, projection, lit);
			}

			// --- metallic / smoothness ---
			// HDRP computes the diffuse color of subsurface-scattering and translucent materials without
			// metallic (Lit.hlsl, ConvertSurfaceDataToBSDFData). URP can't separate the two: a metallic
			// translucent plastic would lose its diffuse color and, when transparent, turn nearly opaque
			// through URP's reflectivity-raised alpha. Treat those materials as dielectrics.
			var dielectric = shader == _translucentShader || IsDiffuseDielectric(lit);
			material.SetFloat(MetallicId, dielectric ? 0f : lit.Metallic);
			material.SetFloat(SmoothnessId, lit.Smoothness);

			// --- mask map ---
			if (lit.MaskMap != null && !string.IsNullOrWhiteSpace(lit.MaskMap.TextureId)
				&& lit.MaskPacking == VpeMaskPackings.HdrpMaskMap) {
				var mask = textures?.Get(lit.MaskMap.TextureId);
				if (mask) {
					var metallicRemap = dielectric ? Vector2.zero : lit.MetallicRemap;
					ApplyMaskMap(material, mask, metallicRemap, lit.SmoothnessRemap, lit.AoRemap, textures);
				}
			}

			// --- normal map ---
			// Source normals are plain RGB (alpha=1); URP's UnpackNormalmapRGorAG reads X from R*A,
			// so a plain RGB normal samples correctly without the AG repack HDRP needs.
			var normalTex = ResolveTexture(lit.NormalMap?.TextureId, textures, imported, "_BumpMap");
			if (normalTex) {
				material.SetTexture(BumpMapId, normalTex);
				material.SetFloat(BumpScaleId, lit.NormalMap.Strength);
				material.EnableKeyword("_NORMALMAP");
				ApplyScaleOffset(material, BumpMapId, lit.NormalMap.Offset, lit.NormalMap.Scale);
			}

			// --- emissive ---
			// Authored emissive colors are HDRP-physical (nits); map them into URP's unitless
			// emission through the shared reference-exposure scale.
			var emissive = (Color)lit.Emissive.Color * UrpPhysicalUnits.EmissiveScale;
			emissive.a = 1f;
			if (emissive.maxColorComponent > 0.0001f) {
				material.SetColor(EmissionColorId, emissive);
				var emissiveTex = ResolveTexture(lit.Emissive.Texture, textures, imported, "_EmissionMap");
				if (emissiveTex) {
					material.SetTexture(EmissionMapId, emissiveTex);
				}
				material.EnableKeyword("_EMISSION");
				material.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeDirectEmission | MaterialGlobalIlluminationFlags.RealtimeIndirectEmission;
			} else {
				material.globalIlluminationFlags = MaterialGlobalIlluminationFlags.EmissiveIsBlack;
			}

			ApplySurface(material, lit);
			if (lit.SurfaceType == VpeSurfaceTypes.Transparent && lit.RefractionModel != VpeRefractionModels.None) {
				ApplyRefractionFallback(material, lit);
			}

			material.SetFloat(CullId, lit.DoubleSided ? (float)CullMode.Off : (float)CullMode.Back);
			material.doubleSidedGI = lit.DoubleSidedGi;

			return material;
		}

		private static void ApplyTransmission(Material material, VpeLitProfile lit, IVpeTextureProvider textures)
		{
			var map = ResolveTexture(lit.ThicknessMap, textures, null, null);
			if (map) {
				material.SetTexture("_ThicknessMap", map);
			}
			var range = map ? lit.ThicknessRemap : new Vector2(lit.Thickness, lit.Thickness);
			var mask = lit.Hdrp?.TransmissionMask ?? -1f;
			// The metallic workflow leaves Lit's specular slot free. Keep its UnityPerMaterial
			// layout so the forward pass can share URP's depth, shadow and motion passes.
			material.SetVector("_SpecColor", new Vector4(range.x, range.y, mask < 0f ? 1f : mask, 0f));
		}

		// HDRP material types (_MaterialID): 0 = subsurface scattering, 5 = translucent. Without an explicit
		// id, HdrpMaterialResolver picks translucent for transparent profiles with transmission.
		private static bool IsDiffuseDielectric(VpeLitProfile lit)
		{
			var materialId = lit.Hdrp?.MaterialId ?? -1;
			if (materialId < 0) {
				materialId = lit.HasTransmission && lit.SurfaceType == VpeSurfaceTypes.Transparent ? 5 : 1;
			}
			return materialId == 0 || materialId == 5;
		}

		// HDRP MaskMap packs R=metallic, G=AO, B=detail, A=smoothness, and with a mask present HDRP ignores
		// the metallic/smoothness scalars: each channel is lerp(remapMin, remapMax, channel). URP/Lit reads
		// metallic from R and smoothness from A of _MetallicGlossMap, and AO from G of _OcclusionMap, so one
		// texture feeds both slots; UrpMaskRemap bakes the remaps URP can't express into that texture.
		private static void ApplyMaskMap(Material material, Texture2D mask, Vector2 metallicRemap, Vector2 smoothnessRemap,
			Vector2 aoRemap, IVpeTextureProvider textures)
		{
			var remapped = UrpMaskRemap.Resolve(mask, metallicRemap, smoothnessRemap, aoRemap, textures);
			material.SetFloat(MetallicId, remapped.Metallic);
			material.SetFloat(SmoothnessId, remapped.Smoothness);
			if (!remapped.Mask) {
				// Every channel constant: the scalars say it all.
				return;
			}
			material.SetTexture(MetallicGlossMapId, remapped.Mask);
			material.EnableKeyword("_METALLICSPECGLOSSMAP");
			if (remapped.OcclusionStrength > 0f) {
				material.SetTexture(OcclusionMapId, remapped.Mask);
				material.EnableKeyword("_OCCLUSIONMAP");
				material.SetFloat(OcclusionStrengthId, remapped.OcclusionStrength);
			}
		}

		// Unlit surfaces (neon signs, screens, painted backdrops): their colour as authored, like HDRP's unlit,
		// which isn't exposed either.
		internal static Material BuildUnlit(string name, VpeUnlitProfile unlit, IVpeTextureProvider textures, Material imported)
		{
			if (unlit == null || !UnlitTemplate) {
				return null;
			}
			var material = new Material(UnlitTemplate) { name = name, enableInstancing = true };
			var baseColor = unlit.BaseColor ?? new VpeColorAndTexture();
			material.SetColor(BaseColorId, (Color)baseColor.Color);
			var baseTex = ResolveTexture(baseColor.Texture, textures, imported, "_BaseMap");
			if (!baseTex && baseColor.Texture != null) {
				// glTFast's graphs name the glTF's base colour map so
				baseTex = ResolveTexture((string)null, null, imported, "baseColorTexture");
			}
			if (baseTex) {
				material.SetTexture(BaseMapId, baseTex);
				ApplyScaleOffset(material, BaseMapId, baseColor.Texture);
			}
			ApplySurface(material, unlit.SurfaceType, unlit.AlphaCutoff, VpeBlendModes.Alpha, false);
			material.SetFloat(CullId, unlit.DoubleSided ? (float)CullMode.Off : (float)CullMode.Back);
			material.doubleSidedGI = unlit.DoubleSided;
			return material;
		}

		private static void ApplySurface(Material material, VpeLitProfile lit)
			=> ApplySurface(material, lit.SurfaceType, lit.AlphaCutoff, lit.BlendMode, lit.Hdrp?.BlendModePreserveSpecularLighting ?? true);

		private static void ApplySurface(Material material, string surfaceType, float alphaCutoff, string blendMode, bool preserveSpecular)
		{
			switch (surfaceType) {
				case VpeSurfaceTypes.Transparent:
					material.SetFloat(SurfaceId, 1f);
					material.SetFloat(AlphaClipId, 0f);
					material.DisableKeyword("_ALPHATEST_ON");
					material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
					material.EnableKeyword("_TRANSPARENT_RECEIVE_FOG");
					material.SetFloat(ZWriteId, 0f);
					material.SetOverrideTag("RenderType", "Transparent");
					material.renderQueue = (int)RenderQueue.Transparent;
					ApplyBlend(material, blendMode, preserveSpecular);
					break;

				case VpeSurfaceTypes.AlphaTest:
					material.SetFloat(SurfaceId, 0f);
					material.SetFloat(AlphaClipId, 1f);
					material.SetFloat(CutoffId, alphaCutoff);
					material.EnableKeyword("_ALPHATEST_ON");
					material.DisableKeyword("_SURFACE_TYPE_TRANSPARENT");
					material.DisableKeyword("_TRANSPARENT_RECEIVE_FOG");
					material.SetFloat(SrcBlendId, (float)BlendMode.One);
					material.SetFloat(DstBlendId, (float)BlendMode.Zero);
					material.SetFloat(ZWriteId, 1f);
					material.SetOverrideTag("RenderType", "TransparentCutout");
					material.renderQueue = (int)RenderQueue.AlphaTest;
					break;

				default: // Opaque
					material.SetFloat(SurfaceId, 0f);
					material.SetFloat(AlphaClipId, 0f);
					material.DisableKeyword("_ALPHATEST_ON");
					material.DisableKeyword("_SURFACE_TYPE_TRANSPARENT");
					material.DisableKeyword("_TRANSPARENT_RECEIVE_FOG");
					material.SetFloat(SrcBlendId, (float)BlendMode.One);
					material.SetFloat(DstBlendId, (float)BlendMode.Zero);
					material.SetFloat(ZWriteId, 1f);
					material.SetOverrideTag("RenderType", "Opaque");
					material.renderQueue = (int)RenderQueue.Geometry;
					break;
			}
		}

		// URP has no refraction. HDRP's refracting plastics (bumper caps, plastic posts) get their color almost
		// entirely from tinting what is seen through them, with a base alpha close to zero: alpha-blended as
		// authored, they vanish. Here, the light the plastic absorbs becomes coverage instead: the less it
		// transmits, the more opaque it gets, colored like the light it lets through.
		private static void ApplyRefractionFallback(Material material, VpeLitProfile lit)
		{
			var transmittance = (Color)lit.TransmittanceColor;
			var maxTransmittance = transmittance.maxColorComponent;
			if (maxTransmittance <= 0.0001f) {
				return;
			}
			var absorbed = 1f - (transmittance.r + transmittance.g + transmittance.b) / 3f;
			var baseColor = (Color)lit.BaseColor.Color;
			var hue = transmittance / maxTransmittance;
			material.SetColor(BaseColorId, new Color(baseColor.r * hue.r, baseColor.g * hue.g, baseColor.b * hue.b,
				Mathf.Max(baseColor.a, Mathf.Clamp01(absorbed))));
		}

		private static void ApplyBlend(Material material, string blendMode, bool preserveSpecular)
		{
			switch (blendMode) {
				case VpeBlendModes.Additive:
					material.SetFloat(BlendId, 2f);
					material.SetFloat(SrcBlendId, (float)BlendMode.SrcAlpha);
					material.SetFloat(DstBlendId, (float)BlendMode.One);
					break;
				case VpeBlendModes.Premultiply:
					material.SetFloat(BlendId, 1f);
					material.SetFloat(SrcBlendId, (float)BlendMode.One);
					material.SetFloat(DstBlendId, (float)BlendMode.OneMinusSrcAlpha);
					break;
				default: // Alpha
					// With HDRP's "preserve specular lighting" (its default), alpha fades the diffuse part only, so
					// clear plastics keep their reflections. URP/Lit does the same.
					material.SetFloat(BlendId, 0f);
					material.SetFloat(PreserveSpecularId, preserveSpecular ? 1f : 0f);
					material.SetFloat(SrcBlendId, preserveSpecular ? (float)BlendMode.One : (float)BlendMode.SrcAlpha);
					material.SetFloat(DstBlendId, (float)BlendMode.OneMinusSrcAlpha);
					if (preserveSpecular) {
						material.EnableKeyword("_ALPHAPREMULTIPLY_ON");
					}
					break;
			}
		}

		private static Texture ResolveTexture(VpeTextureRef textureRef, IVpeTextureProvider textures, Material imported, string importedProperty)
		{
			return ResolveTexture(textureRef?.TextureId, textures, imported, importedProperty);
		}

		private static Texture ResolveTexture(string textureId, IVpeTextureProvider textures, Material imported, string importedProperty)
		{
			Texture texture = null;
			if (!string.IsNullOrWhiteSpace(textureId)) {
				texture = textures?.Get(textureId);
			}
			if (!texture && imported && !string.IsNullOrEmpty(importedProperty) && imported.HasProperty(importedProperty)) {
				texture = imported.GetTexture(importedProperty);
			}
			return texture;
		}

		private static void ApplyScaleOffset(Material material, int propertyId, VpeTextureRef textureRef)
		{
			if (textureRef != null) {
				ApplyScaleOffset(material, propertyId, textureRef.Offset, textureRef.Scale);
			}
		}

		private static void ApplyScaleOffset(Material material, int propertyId, Vector2 offset, Vector2 scale)
		{
			material.SetTextureOffset(propertyId, offset);
			material.SetTextureScale(propertyId, scale);
		}
	}
}

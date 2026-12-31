// A room's lightmap, baked in HDRP's units (radiance before its exposure), scaled into URP's: out = _Scale * in.
// One mip at a time: _Lod is the one read.
// Used by UrpRoomEnvironmentApplier.AdaptLightmap.
Shader "Hidden/VPE/URP/LightmapScale"
{
	Properties
	{
		_MainTex ("Lightmap", 2D) = "black" {}
	}
	SubShader
	{
		Cull Off ZWrite Off ZTest Always
		Pass
		{
			CGPROGRAM
			#pragma vertex vert_img
			#pragma fragment frag
			// tex2Dlod
			#pragma target 3.0
			#include "UnityCG.cginc"

			sampler2D _MainTex;
			float _Scale;
			float _Lod;

			float4 frag(v2f_img i) : SV_Target
			{
				float4 color = tex2Dlod(_MainTex, float4(i.uv, 0, _Lod));
				return float4(color.rgb * _Scale, 1);
			}
			ENDCG
		}
	}
}

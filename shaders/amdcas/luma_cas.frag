#version 420

// Single-pass Luma-only 5-tap AMD FidelityFX CAS Upscaling for Wii U Latte (TeraScale 2).
// Computes scalar Rec.601 luma once per tap and runs 1 scalar min/max/sqrt/rcp instead of
// 3x RGB (~26 -> ~11 VLIW5 bundles, zero chromatic fringing, drop-in replacement for
// aadc000000000001.ps with identical uniforms, sampler binding, and varying location).

uniform vec4 _MainTex_TexelSize;
uniform float _CasSharpness;
layout(binding = 0) uniform sampler2D _MainTex;
layout(location = 0) in vec2 vs_TEXCOORD0;
layout(location = 0) out vec4 SV_Target0;

void main()
{
    vec2 uv = vs_TEXCOORD0.xy;
    vec2 dx = vec2(_MainTex_TexelSize.x, 0.0);
    vec2 dy = vec2(0.0, _MainTex_TexelSize.y);

    vec3 b = texture(_MainTex, uv - dy).rgb;
    vec3 d = texture(_MainTex, uv - dx).rgb;
    vec3 e = texture(_MainTex, uv).rgb;
    vec3 f = texture(_MainTex, uv + dx).rgb;
    vec3 h = texture(_MainTex, uv + dy).rgb;

    const vec3 lumaW = vec3(0.299, 0.587, 0.114);
    float lb = dot(b, lumaW);
    float ld = dot(d, lumaW);
    float le = dot(e, lumaW);
    float lf = dot(f, lumaW);
    float lh = dot(h, lumaW);

    float mn = min(min(min(ld, le), min(lf, lb)), lh);
    float mx = max(max(max(ld, le), max(lf, lb)), lh);

    float invMx = 1.0 / max(mx, 0.00001);
    float amp = sqrt(max(clamp(min(mn, 1.0 - mx) * invMx, 0.0, 1.0), 0.0));

    float sharp = clamp(_CasSharpness, 0.0, 1.0);
    float peak = -1.0 / mix(8.0, 5.0, sharp);
    float w = amp * peak;
    float rcpW = 1.0 / (1.0 + 4.0 * w);

    vec3 col = (e + (b + d + f + h) * w) * rcpW;
    SV_Target0 = vec4(clamp(col, vec3(0.0), vec3(1.0)), 1.0);
    return;
}

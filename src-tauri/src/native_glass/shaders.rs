// HLSL shaders for Nectar's Native Liquid Glass Engine:
// - Fullscreen triangle vertex shader (SV_VertexID)
// - Dual-Kawase downsample & upsample blur passes (GPU-resident pyramid)
// - Optical Liquid Glass composition (refraction, chromatic dispersion, adaptive contrast, sculpted rim)

pub const VS_FULLSCREEN: &str = r#"
struct VSOut {
    float4 pos : SV_Position;
    float2 uv  : TEXCOORD0;
};

VSOut main(uint id : SV_VertexID) {
    VSOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.uv = uv;
    o.pos = float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    return o;
}
"#;

pub const PS_KAWASE_DOWN: &str = r#"
Texture2D srcTex : register(t0);
SamplerState linClamp : register(s0);

cbuffer KawaseParams : register(b0) {
    float2 texelSize;
    float offset;
    float _pad;
};

float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target {
    float2 d = texelSize * (0.5 + offset);
    float4 c = srcTex.Sample(linClamp, uv) * 4.0;
    c += srcTex.Sample(linClamp, uv - d);
    c += srcTex.Sample(linClamp, uv + d);
    c += srcTex.Sample(linClamp, uv + float2(d.x, -d.y));
    c += srcTex.Sample(linClamp, uv + float2(-d.x, d.y));
    return c * 0.125;
}
"#;

pub const PS_KAWASE_UP: &str = r#"
Texture2D srcTex : register(t0);
SamplerState linClamp : register(s0);

cbuffer KawaseParams : register(b0) {
    float2 texelSize;
    float offset;
    float _pad;
};

float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target {
    float2 d = texelSize * (0.5 + offset);
    float4 c = 0.0;
    c += srcTex.Sample(linClamp, uv + float2(-d.x * 2.0, 0.0));
    c += srcTex.Sample(linClamp, uv + float2(-d.x, d.y)) * 2.0;
    c += srcTex.Sample(linClamp, uv + float2(0.0, d.y * 2.0));
    c += srcTex.Sample(linClamp, uv + float2(d.x, d.y)) * 2.0;
    c += srcTex.Sample(linClamp, uv + float2(d.x * 2.0, 0.0));
    c += srcTex.Sample(linClamp, uv + float2(d.x, -d.y)) * 2.0;
    c += srcTex.Sample(linClamp, uv + float2(0.0, -d.y * 2.0));
    c += srcTex.Sample(linClamp, uv + float2(-d.x, -d.y)) * 2.0;
    return c * (1.0 / 12.0);
}
"#;

pub const PS_LIQUID_GLASS: &str = r#"
Texture2D sharpBg : register(t0);
Texture2D blurBg  : register(t1);
SamplerState linClamp : register(s0);

cbuffer GlassParams : register(b0) {
    float4 surfaceRect;    // x, y, width, height in monitor-UV space [0..1]
    float2 pixelSize;      // surface width, height in physical pixels
    float cornerRadius;    // in physical pixels
    float refraction;      // 0.0 .. 1.0
    float dispersion;      // 0.0 .. 1.0
    float tintOpacity;     // 0.0 .. 1.0
    float edgeHighlight;   // 0.0 .. 1.0
    float lightMode;       // 0.0 = dark abyssal glass, 1.0 = daylight sea glass
    float2 texelSize;      // 1 / monitorWidth, 1 / monitorHeight
    float2 _pad;
};

float sdRoundedBox(float2 p, float2 b, float r) {
    float2 q = abs(p) - b + r;
    return min(max(q.x, q.y), 0.0) + length(max(q, 0.0)) - r;
}

float2 sdRoundedBoxGrad(float2 p, float2 b, float r) {
    float eps = 0.75;
    float dx = sdRoundedBox(p + float2(eps, 0.0), b, r) - sdRoundedBox(p - float2(eps, 0.0), b, r);
    float dy = sdRoundedBox(p + float2(0.0, eps), b, r) - sdRoundedBox(p - float2(0.0, eps), b, r);
    float2 g = float2(dx, dy);
    float len = length(g);
    return len > 1e-4 ? (g / len) : float2(0.0, 0.0);
}

float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target {
    float2 halfSize = pixelSize * 0.5;
    float r = clamp(cornerRadius, 1.0, min(halfSize.x, halfSize.y));
    float2 localPx = (uv - 0.5) * pixelSize;

    float d = sdRoundedBox(localPx, halfSize, r);
    float aa = 1.15;
    float mask = 1.0 - smoothstep(-aa, aa, d);
    if (mask <= 0.001) {
        discard;
    }

    // Optical rim zone: strongest refraction & Fresnel within ~14px of the sculpted edge
    float rimZone = 1.0 - smoothstep(0.0, 14.0, max(0.0, -d));
    float2 normal2d = sdRoundedBoxGrad(localPx, halfSize, r);

    // Map surface UV to monitor desktop UV
    float2 bgUv = surfaceRect.xy + uv * surfaceRect.zw;

    // Snell-inspired edge refraction + subtle lens curvature
    float refractPx = (refraction * 18.0) * rimZone * rimZone;
    float2 refractOffset = -normal2d * refractPx * texelSize;
    float2 refractedUv = clamp(bgUv + refractOffset, float2(0.001, 0.001), float2(0.999, 0.999));

    // Subtle chromatic dispersion along the rim normal
    float dispScale = dispersion * 2.6 * rimZone;
    float2 dispOffset = normal2d * dispScale * texelSize;
    float3 refractedSharp;
    refractedSharp.r = sharpBg.Sample(linClamp, clamp(refractedUv + dispOffset, 0.001, 0.999)).r;
    refractedSharp.g = sharpBg.Sample(linClamp, refractedUv).g;
    refractedSharp.b = sharpBg.Sample(linClamp, clamp(refractedUv - dispOffset, 0.001, 0.999)).b;

    float3 blurred = blurBg.Sample(linClamp, refractedUv).rgb;

    // Blend blurred interior with optical rim refraction
    float3 glassBg = lerp(blurred, refractedSharp, rimZone * 0.55);

    // Adaptive contrast: measure local background luminance
    float bgLuma = dot(blurred, float3(0.299, 0.587, 0.114));

    // Restrained neutral/aqua-slate glass tint (avoids artificial neon teal)
    float3 darkTint  = float3(0.075, 0.105, 0.135);
    float3 lightTint = float3(0.90, 0.95, 0.97);
    float3 baseTint  = lerp(darkTint, lightTint, lightMode);

    // Increase frost slightly over very bright/busy backgrounds in dark mode (or dark backgrounds in light mode)
    float adaptiveBoost = lerp(bgLuma * 0.14, (1.0 - bgLuma) * 0.10, lightMode);
    float effectiveTint = clamp(tintOpacity + adaptiveBoost, 0.05, 0.55);

    float3 color = lerp(glassBg, baseTint, effectiveTint);

    // Sculpted inner specular highlight (top-left light source) + subtle rim caustics
    float edgeBand = 1.0 - smoothstep(0.0, 2.2, abs(d + 1.0));
    float topLeftBias = saturate(dot(-normal2d, normalize(float2(-0.65, -0.76))) * 0.5 + 0.5);
    float fresnel = pow(rimZone, 2.2) * (0.35 + 0.65 * topLeftBias);

    float3 specColor = lerp(float3(0.76, 0.90, 0.96), float3(1.0, 1.0, 1.0), lightMode);
    color += specColor * (edgeBand * 0.28 + fresnel * 0.18) * edgeHighlight;

    // Subtle bottom inner shadow for physical thickness
    float bottomBias = saturate(dot(normal2d, float2(0.0, 1.0)));
    color *= 1.0 - (bottomBias * rimZone * 0.08 * (1.0 - lightMode * 0.5));

    // Premultiplied alpha output for DXGI_ALPHA_MODE_PREMULTIPLIED
    float outAlpha = mask;
    return float4(color * outAlpha, outAlpha);
}
"#;

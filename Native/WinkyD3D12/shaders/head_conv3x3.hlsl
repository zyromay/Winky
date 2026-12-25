// Head Conv 3x3: Input lr [3, H, W] FP32 NCHW -> (lr - 0.45, zero-padded!) -> Conv3x3 + Bias -> FP16 NHWC [H, W, D]
// Weights WBuf: [27, D] FP16 where k = (ky*3 + kx)*3 + ic; BBuf: [D] FP16
// Threadgroup: tx=0..7 (8 uint2 = 32 channels coalesced), ty=0..7 (8 cols X; each thread does 8 rows Y)
// Dispatch: (W/8, H/8, D/32)
cbuffer Params : register(b0) { uint H; uint W; uint D; uint pad0; };

ByteAddressBuffer LrBuf : register(t0);
ByteAddressBuffer WBuf  : register(t1);
ByteAddressBuffer BBuf  : register(t2);
RWByteAddressBuffer YBuf : register(u0);

uint h2_to_u32(float16_t2 h) { return uint(asuint16(h.x)) | (uint(asuint16(h.y)) << 16); }
float16_t2 u32_to_h2(uint u) { return float16_t2(asfloat16(uint16_t(u)), asfloat16(uint16_t(u >> 16))); }

groupshared float3 patchS[10][10]; // 10x10 RGB (x - 0.45), zero outside [0..W-1, 0..H-1]

[numthreads(8, 8, 1)]
void main(uint3 gtid : SV_GroupThreadID, uint3 gid : SV_GroupID) {
    uint tx = gtid.x; // 0..7 -> 8 * 4 = 32 channels
    uint ty = gtid.y; // 0..7 -> 8 cols X
    uint tid = ty * 8u + tx; // 0..63

    int x0 = int(gid.x * 8u) - 1;
    int y0 = int(gid.y * 8u) - 1;
    uint hw = H * W;

    for (uint p = tid; p < 100u; p += 64u) {
        uint sy = p / 10u;
        uint sx = p - sy * 10u;
        int gy = y0 + int(sy);
        int gx = x0 + int(sx);
        float3 rgb = float3(0.0f, 0.0f, 0.0f);
        if (gy >= 0 && gy < int(H) && gx >= 0 && gx < int(W)) {
            uint idx = uint(gy) * W + uint(gx);
            rgb.x = LrBuf.Load<float>((0u * hw + idx) * 4u) - 0.45f;
            rgb.y = LrBuf.Load<float>((1u * hw + idx) * 4u) - 0.45f;
            rgb.z = LrBuf.Load<float>((2u * hw + idx) * 4u) - 0.45f;
        }
        patchS[sy][sx] = rgb;
    }
    GroupMemoryBarrierWithGroupSync();

    uint D4 = D >> 2;
    uint d4 = gid.z * 8u + tx;
    uint2 bU = BBuf.Load2(d4 * 8u);
    float4 bias = float4(float2(u32_to_h2(bU.x)), float2(u32_to_h2(bU.y)));

    float4 acc[8];
    [unroll] for (uint r = 0; r < 8u; r++) acc[r] = bias;

    [unroll]
    for (uint ky = 0; ky < 3u; ky++) {
        [unroll]
        for (uint kx = 0; kx < 3u; kx++) {
            uint kBase = (ky * 3u + kx) * 3u;
            uint2 w0u = WBuf.Load2(((kBase + 0u) * D4 + d4) * 8u);
            uint2 w1u = WBuf.Load2(((kBase + 1u) * D4 + d4) * 8u);
            uint2 w2u = WBuf.Load2(((kBase + 2u) * D4 + d4) * 8u);
            float4 w0 = float4(float2(u32_to_h2(w0u.x)), float2(u32_to_h2(w0u.y)));
            float4 w1 = float4(float2(u32_to_h2(w1u.x)), float2(u32_to_h2(w1u.y)));
            float4 w2 = float4(float2(u32_to_h2(w2u.x)), float2(u32_to_h2(w2u.y)));
            uint sx = ty + kx;
            [unroll]
            for (uint r = 0; r < 8u; r++) {
                float3 px = patchS[r + ky][sx];
                acc[r] = mad(px.x, w0, acc[r]);
                acc[r] = mad(px.y, w1, acc[r]);
                acc[r] = mad(px.z, w2, acc[r]);
            }
        }
    }

    uint gxOut = gid.x * 8u + ty;
    uint gyBase = gid.y * 8u;
    [unroll]
    for (uint r = 0; r < 8u; r++) {
        uint2 outU = uint2(h2_to_u32(float16_t2(acc[r].xy)), h2_to_u32(float16_t2(acc[r].zw)));
        YBuf.Store2(((gyBase + r) * W + gxOut) * D4 * 8u + d4 * 8u, outU);
    }
}

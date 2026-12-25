// Fused Dual 1x1 GEMM + Sigmoid + Multiply (FP16 SM 6.2 with packed uint4/uint2 LDS)
// Y = (A * Wv + Bv) * sigmoid(A * Wg + Bg); M%64==0, N%64==0, K%32==0
// Dispatch: (N/64, M/64, 1)
cbuffer Params : register(b0) { uint M; uint N; uint K; uint pad0; };

ByteAddressBuffer ABuf  : register(t0);
ByteAddressBuffer WvBuf : register(t1);
ByteAddressBuffer BvBuf : register(t2);
ByteAddressBuffer WgBuf : register(t3);
ByteAddressBuffer BgBuf : register(t4);
RWByteAddressBuffer YBuf : register(u0);

float16_t2 u32_to_h2(uint u) { return float16_t2(asfloat16(uint16_t(u)), asfloat16(uint16_t(u >> 16))); }
uint h2_to_u32(float16_t2 h) { return uint(asuint16(h.x)) | (uint(asuint16(h.y)) << 16); }

groupshared uint4 As[32][8];
groupshared uint2 BsV[32][16];
groupshared uint2 BsG[32][16];

[numthreads(16, 8, 1)]
void main(uint3 gtid : SV_GroupThreadID, uint3 gid : SV_GroupID) {
    uint tx = gtid.x, ty = gtid.y, tid = ty * 16u + tx;
    uint mBase = gid.y * 64u, n4Base = gid.x * 16u;
    uint K2 = K >> 1, N4 = N >> 2;

    float16_t2 accV0[8], accV1[8], accG0[8], accG1[8];
    [unroll] for (uint r = 0; r < 8u; r++) {
        accV0[r] = 0; accV1[r] = 0; accG0[r] = 0; accG1[r] = 0;
    }

    uint aM8 = tid >> 4, aK2 = tid & 15u;
    uint bRow0 = tid >> 4, bCol4 = tid & 15u;

    for (uint kb = 0; kb < K; kb += 32u) {
        uint kb2 = kb >> 1;
        uint row0 = mBase + aM8 * 8u;
        uint p0 = ABuf.Load(((row0 + 0u) * K2 + kb2 + aK2) * 4u);
        uint p1 = ABuf.Load(((row0 + 1u) * K2 + kb2 + aK2) * 4u);
        uint p2 = ABuf.Load(((row0 + 2u) * K2 + kb2 + aK2) * 4u);
        uint p3 = ABuf.Load(((row0 + 3u) * K2 + kb2 + aK2) * 4u);
        uint p4 = ABuf.Load(((row0 + 4u) * K2 + kb2 + aK2) * 4u);
        uint p5 = ABuf.Load(((row0 + 5u) * K2 + kb2 + aK2) * 4u);
        uint p6 = ABuf.Load(((row0 + 6u) * K2 + kb2 + aK2) * 4u);
        uint p7 = ABuf.Load(((row0 + 7u) * K2 + kb2 + aK2) * 4u);

        As[aK2 * 2u + 0u][aM8] = uint4(
            (p0 & 0xFFFFu) | ((p1 & 0xFFFFu) << 16), (p2 & 0xFFFFu) | ((p3 & 0xFFFFu) << 16),
            (p4 & 0xFFFFu) | ((p5 & 0xFFFFu) << 16), (p6 & 0xFFFFu) | ((p7 & 0xFFFFu) << 16));
        As[aK2 * 2u + 1u][aM8] = uint4(
            (p0 >> 16) | (p1 & 0xFFFF0000u), (p2 >> 16) | (p3 & 0xFFFF0000u),
            (p4 >> 16) | (p5 & 0xFFFF0000u), (p6 >> 16) | (p7 & 0xFFFF0000u));

        [unroll]
        for (uint s = 0; s < 4u; s++) {
            uint kLoc = bRow0 + s * 8u;
            uint idx4 = (kb + kLoc) * N4 + n4Base + bCol4;
            BsV[kLoc][bCol4] = WvBuf.Load2(idx4 * 8u);
            BsG[kLoc][bCol4] = WgBuf.Load2(idx4 * 8u);
        }
        GroupMemoryBarrierWithGroupSync();

        for (uint k = 0; k < 32u; k += 4u) {
            [unroll]
            for (uint dk = 0; dk < 4u; dk++) {
                uint kk = k + dk;
                uint4 au = As[kk][ty];
                uint2 bvu = BsV[kk][tx];
                uint2 bgu = BsG[kk][tx];
                float16_t2 bv0 = u32_to_h2(bvu.x), bv1 = u32_to_h2(bvu.y);
                float16_t2 bg0 = u32_to_h2(bgu.x), bg1 = u32_to_h2(bgu.y);
                float16_t2 a01 = u32_to_h2(au.x), a23 = u32_to_h2(au.y), a45 = u32_to_h2(au.z), a67 = u32_to_h2(au.w);
                float16_t2 a[8] = { a01.xx, a01.yy, a23.xx, a23.yy, a45.xx, a45.yy, a67.xx, a67.yy };
                [unroll]
                for (uint r = 0; r < 8u; r++) {
                    accV0[r] = mad(a[r], bv0, accV0[r]);
                    accV1[r] = mad(a[r], bv1, accV1[r]);
                    accG0[r] = mad(a[r], bg0, accG0[r]);
                    accG1[r] = mad(a[r], bg1, accG1[r]);
                }
            }
        }
        GroupMemoryBarrierWithGroupSync();
    }

    uint n4 = n4Base + tx;
    uint2 bvU = BvBuf.Load2(n4 * 8u);
    uint2 bgU = BgBuf.Load2(n4 * 8u);
    float4 biasV = float4(float2(u32_to_h2(bvU.x)), float2(u32_to_h2(bvU.y)));
    float4 biasG = float4(float2(u32_to_h2(bgU.x)), float2(u32_to_h2(bgU.y)));

    [unroll]
    for (uint r = 0; r < 8u; r++) {
        float4 v = float4(float2(accV0[r]), float2(accV1[r])) + biasV;
        float4 g = float4(float2(accG0[r]), float2(accG1[r])) + biasG;
        float4 out32 = v * (1.0f / (1.0f + exp(-g)));
        uint2 outU = uint2(h2_to_u32(float16_t2(out32.xy)), h2_to_u32(float16_t2(out32.zw)));
        YBuf.Store2(((mBase + ty * 8u + r) * N4 + n4) * 8u, outU);
    }
}

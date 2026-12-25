// High-throughput FP16 SM 6.2 Tiled GEMM (packed uint4/uint2 LDS, 8x4/thread -> 16 regs!)
// MODE=0: BM=128, BN=64, BK=32, 256th -> Y = A * B + Bias + Res   (down+res, mix+res)
// MODE=1: BM=128, BN=64, BK=32, 256th -> Y[b] = A[b] * B[b]       (Winograd 16-batch, N%64==0, K%32==0, any M!)
// MODE=2: BM=128, BN=64, BK=32, 256th -> Y = A * B + Bias         (to_half, to_full)
// MODE=3: BM=64,  BN=32, BK=16,  64th -> Y[b] = A[b] * B[b]       (Winograd 16-batch small: Fast post 32->32 & up3 16->32)
#ifndef MODE
#define MODE 0
#endif

cbuffer Params : register(b0) { uint M; uint N; uint K; uint pad0; };

ByteAddressBuffer ABuf : register(t0);
ByteAddressBuffer BBuf : register(t1);
#if MODE == 0 || MODE == 2
ByteAddressBuffer BiasBuf : register(t2);
#endif
#if MODE == 0
ByteAddressBuffer ResBuf  : register(t3);
#endif
RWByteAddressBuffer YBuf : register(u0);

float16_t2 u32_to_h2(uint u) { return float16_t2(asfloat16(uint16_t(u)), asfloat16(uint16_t(u >> 16))); }
uint h2_to_u32(float16_t2 h) { return uint(asuint16(h.x)) | (uint(asuint16(h.y)) << 16); }

#if MODE != 3
groupshared uint4 As[32][16];
groupshared uint2 Bs[32][16];

[numthreads(16, 16, 1)]
void main(uint3 gtid : SV_GroupThreadID, uint3 gid : SV_GroupID) {
    uint tx = gtid.x, ty = gtid.y, tid = ty * 16u + tx;
    uint mBase = gid.y * 128u, n4Base = gid.x * 16u;
    uint K2 = K >> 1, N4 = N >> 2;

#if MODE == 1
    uint batch = gid.z;
    uint aB2 = batch * M * K2;
    uint bB4 = batch * K * N4;
    uint yB4 = batch * M * N4;
#else
    uint aB2 = 0u, bB4 = 0u, yB4 = 0u;
#endif

    float16_t2 acc0[8], acc1[8];
    [unroll] for (uint r = 0; r < 8u; r++) { acc0[r] = 0; acc1[r] = 0; }

    uint aM8 = tid >> 4, aK2 = tid & 15u;
    uint bRow0 = tid >> 4, bCol4 = tid & 15u;
    uint mMax = M - 1u;

    for (uint kb = 0; kb < K; kb += 32u) {
        uint kb2 = kb >> 1;
        uint row0 = mBase + aM8 * 8u;
        uint p0 = ABuf.Load((aB2 + min(row0 + 0u, mMax) * K2 + kb2 + aK2) * 4u);
        uint p1 = ABuf.Load((aB2 + min(row0 + 1u, mMax) * K2 + kb2 + aK2) * 4u);
        uint p2 = ABuf.Load((aB2 + min(row0 + 2u, mMax) * K2 + kb2 + aK2) * 4u);
        uint p3 = ABuf.Load((aB2 + min(row0 + 3u, mMax) * K2 + kb2 + aK2) * 4u);
        uint p4 = ABuf.Load((aB2 + min(row0 + 4u, mMax) * K2 + kb2 + aK2) * 4u);
        uint p5 = ABuf.Load((aB2 + min(row0 + 5u, mMax) * K2 + kb2 + aK2) * 4u);
        uint p6 = ABuf.Load((aB2 + min(row0 + 6u, mMax) * K2 + kb2 + aK2) * 4u);
        uint p7 = ABuf.Load((aB2 + min(row0 + 7u, mMax) * K2 + kb2 + aK2) * 4u);

        As[aK2 * 2u + 0u][aM8] = uint4(
            (p0 & 0xFFFFu) | ((p1 & 0xFFFFu) << 16), (p2 & 0xFFFFu) | ((p3 & 0xFFFFu) << 16),
            (p4 & 0xFFFFu) | ((p5 & 0xFFFFu) << 16), (p6 & 0xFFFFu) | ((p7 & 0xFFFFu) << 16));
        As[aK2 * 2u + 1u][aM8] = uint4(
            (p0 >> 16) | (p1 & 0xFFFF0000u), (p2 >> 16) | (p3 & 0xFFFF0000u),
            (p4 >> 16) | (p5 & 0xFFFF0000u), (p6 >> 16) | (p7 & 0xFFFF0000u));

        Bs[bRow0][bCol4]       = BBuf.Load2((bB4 + (kb + bRow0) * N4 + n4Base + bCol4) * 8u);
        Bs[bRow0 + 16u][bCol4] = BBuf.Load2((bB4 + (kb + bRow0 + 16u) * N4 + n4Base + bCol4) * 8u);
        GroupMemoryBarrierWithGroupSync();

        for (uint k = 0; k < 32u; k += 4u) {
            [unroll]
            for (uint dk = 0; dk < 4u; dk++) {
                uint kk = k + dk;
                uint4 au = As[kk][ty];
                uint2 bu = Bs[kk][tx];
                float16_t2 b0 = u32_to_h2(bu.x), b1 = u32_to_h2(bu.y);
                float16_t2 a01 = u32_to_h2(au.x), a23 = u32_to_h2(au.y), a45 = u32_to_h2(au.z), a67 = u32_to_h2(au.w);
                float16_t2 a[8] = { a01.xx, a01.yy, a23.xx, a23.yy, a45.xx, a45.yy, a67.xx, a67.yy };
                [unroll]
                for (uint r = 0; r < 8u; r++) {
                    acc0[r] = mad(a[r], b0, acc0[r]);
                    acc1[r] = mad(a[r], b1, acc1[r]);
                }
            }
        }
        GroupMemoryBarrierWithGroupSync();
    }

    uint n4 = n4Base + tx;
#if MODE == 0
    uint2 biasU = BiasBuf.Load2(n4 * 8u);
    float16_t2 bias0 = u32_to_h2(biasU.x), bias1 = u32_to_h2(biasU.y);
    [unroll]
    for (uint r = 0; r < 8u; r++) {
        uint row = mBase + ty * 8u + r;
        if (row < M) {
            uint idx4 = row * N4 + n4;
            uint2 resU = ResBuf.Load2(idx4 * 8u);
            YBuf.Store2(idx4 * 8u, uint2(h2_to_u32(acc0[r] + bias0 + u32_to_h2(resU.x)),
                                         h2_to_u32(acc1[r] + bias1 + u32_to_h2(resU.y))));
        }
    }
#elif MODE == 2
    uint2 biasU = BiasBuf.Load2(n4 * 8u);
    float16_t2 bias0 = u32_to_h2(biasU.x), bias1 = u32_to_h2(biasU.y);
    [unroll]
    for (uint r = 0; r < 8u; r++) {
        uint row = mBase + ty * 8u + r;
        if (row < M) {
            uint idx4 = row * N4 + n4;
            YBuf.Store2(idx4 * 8u, uint2(h2_to_u32(acc0[r] + bias0), h2_to_u32(acc1[r] + bias1)));
        }
    }
#else
    [unroll]
    for (uint r = 0; r < 8u; r++) {
        uint row = mBase + ty * 8u + r;
        if (row < M) {
            uint idx4 = yB4 + row * N4 + n4;
            YBuf.Store2(idx4 * 8u, uint2(h2_to_u32(acc0[r]), h2_to_u32(acc1[r])));
        }
    }
#endif
}

#else
// MODE == 3: Small Winograd Batched GEMM (BM=64, BN=32, BK=16, 64 threads, 8x4/thread)
// Covers Fast post (32->32) and Fast up.3 (16->32), Dispatch: (N/32, (M+63)/64, 16)
groupshared uint4 As[16][8]; // 2 KB
groupshared uint2 Bs[16][8]; // 1 KB

[numthreads(8, 8, 1)]
void main(uint3 gtid : SV_GroupThreadID, uint3 gid : SV_GroupID) {
    uint tx = gtid.x, ty = gtid.y, tid = ty * 8u + tx; // 0..63
    uint mBase = gid.y * 64u, n4Base = gid.x * 8u;
    uint K2 = K >> 1, N4 = N >> 2, batch = gid.z;
    uint aB2 = batch * M * K2, bB4 = batch * K * N4, yB4 = batch * M * N4;

    float16_t2 acc0[8], acc1[8];
    [unroll] for (uint r = 0; r < 8u; r++) { acc0[r] = 0; acc1[r] = 0; }

    // 64 threads: A [64, 16] = 8 M8 x 8 K2 = 64 -> 1 per thread!
    uint aM8 = tid >> 3, aK2 = tid & 7u;
    // B [16, 32] = 16 x 8 = 128 uint2 -> 2 per thread!
    uint bRow0 = tid >> 3, bCol4 = tid & 7u;
    uint mMax = M - 1u;

    for (uint kb = 0; kb < K; kb += 16u) {
        uint kb2 = kb >> 1;
        uint row0 = mBase + aM8 * 8u;
        uint p0 = ABuf.Load((aB2 + min(row0 + 0u, mMax) * K2 + kb2 + aK2) * 4u);
        uint p1 = ABuf.Load((aB2 + min(row0 + 1u, mMax) * K2 + kb2 + aK2) * 4u);
        uint p2 = ABuf.Load((aB2 + min(row0 + 2u, mMax) * K2 + kb2 + aK2) * 4u);
        uint p3 = ABuf.Load((aB2 + min(row0 + 3u, mMax) * K2 + kb2 + aK2) * 4u);
        uint p4 = ABuf.Load((aB2 + min(row0 + 4u, mMax) * K2 + kb2 + aK2) * 4u);
        uint p5 = ABuf.Load((aB2 + min(row0 + 5u, mMax) * K2 + kb2 + aK2) * 4u);
        uint p6 = ABuf.Load((aB2 + min(row0 + 6u, mMax) * K2 + kb2 + aK2) * 4u);
        uint p7 = ABuf.Load((aB2 + min(row0 + 7u, mMax) * K2 + kb2 + aK2) * 4u);

        As[aK2 * 2u + 0u][aM8] = uint4(
            (p0 & 0xFFFFu) | ((p1 & 0xFFFFu) << 16), (p2 & 0xFFFFu) | ((p3 & 0xFFFFu) << 16),
            (p4 & 0xFFFFu) | ((p5 & 0xFFFFu) << 16), (p6 & 0xFFFFu) | ((p7 & 0xFFFFu) << 16));
        As[aK2 * 2u + 1u][aM8] = uint4(
            (p0 >> 16) | (p1 & 0xFFFF0000u), (p2 >> 16) | (p3 & 0xFFFF0000u),
            (p4 >> 16) | (p5 & 0xFFFF0000u), (p6 >> 16) | (p7 & 0xFFFF0000u));

        Bs[bRow0][bCol4]      = BBuf.Load2((bB4 + (kb + bRow0) * N4 + n4Base + bCol4) * 8u);
        Bs[bRow0 + 8u][bCol4] = BBuf.Load2((bB4 + (kb + bRow0 + 8u) * N4 + n4Base + bCol4) * 8u);
        GroupMemoryBarrierWithGroupSync();

        for (uint k = 0; k < 16u; k += 4u) {
            [unroll]
            for (uint dk = 0; dk < 4u; dk++) {
                uint kk = k + dk;
                uint4 au = As[kk][ty];
                uint2 bu = Bs[kk][tx];
                float16_t2 b0 = u32_to_h2(bu.x), b1 = u32_to_h2(bu.y);
                float16_t2 a01 = u32_to_h2(au.x), a23 = u32_to_h2(au.y), a45 = u32_to_h2(au.z), a67 = u32_to_h2(au.w);
                float16_t2 a[8] = { a01.xx, a01.yy, a23.xx, a23.yy, a45.xx, a45.yy, a67.xx, a67.yy };
                [unroll]
                for (uint r = 0; r < 8u; r++) {
                    acc0[r] = mad(a[r], b0, acc0[r]);
                    acc1[r] = mad(a[r], b1, acc1[r]);
                }
            }
        }
        GroupMemoryBarrierWithGroupSync();
    }

    uint n4 = n4Base + tx;
    [unroll]
    for (uint r = 0; r < 8u; r++) {
        uint row = mBase + ty * 8u + r;
        if (row < M) {
            uint idx4 = yB4 + row * N4 + n4;
            YBuf.Store2(idx4 * 8u, uint2(h2_to_u32(acc0[r]), h2_to_u32(acc1[r])));
        }
    }
}
#endif

// Winograd F(2x2, 3x3) Output Transform (FP16 SM 6.2)
// OUT_MODE=0: Y = max(0, A^T * M * A + Bias)           (local, pre.a, post.a)
// OUT_MODE=1: Y = A^T * M * A + Bias + Res             (pre.b, post.b)
// OUT_MODE=2: Y = PixelShuffle2(max(0, A^T * M * A + Bias))  (up.0, up.3; channels pre-ordered [sy,sx,co]!)
// Dispatch: ((nTiles+7)/8, (C+63)/64, 1)
#ifndef OUT_MODE
#define OUT_MODE 0
#endif

cbuffer Params : register(b0) { uint H; uint W; uint C; uint pad0; };

ByteAddressBuffer MBuf : register(t0);
ByteAddressBuffer BBuf : register(t1);
#if OUT_MODE == 1
ByteAddressBuffer ResBuf : register(t2);
#endif
RWByteAddressBuffer YBuf : register(u0);

[numthreads(16, 8, 1)]
void main(uint3 gtid : SV_GroupThreadID, uint3 gid : SV_GroupID) {
    uint tc = gtid.x;
    uint tt = gtid.y;

    uint nTilesW = W >> 1;
    uint nTilesH = H >> 1;
    uint nTiles = nTilesH * nTilesW;
    uint tileIdx = gid.x * 8u + tt;
    uint C4 = C >> 2;
    uint c4 = gid.y * 16u + tc;
    if (tileIdx >= nTiles || c4 >= C4) return;

    uint stride4 = nTiles * C4;
    uint base4 = tileIdx * C4 + c4;

    float4 m[4][4];
    [unroll]
    for (uint i = 0; i < 4u; i++)
        [unroll]
        for (uint j = 0; j < 4u; j++)
            m[i][j] = float4(MBuf.Load<float16_t4>(((i * 4u + j) * stride4 + base4) * 8u));

    float4 s0[4], s1[4];
    [unroll]
    for (uint j = 0; j < 4u; j++) {
        s0[j] = m[0][j] + m[1][j] + m[2][j];
        s1[j] = m[1][j] - m[2][j] - m[3][j];
    }

    float4 bias = float4(BBuf.Load<float16_t4>(c4 * 8u));
    float4 y00 = (s0[0] + s0[1] + s0[2]) + bias;
    float4 y01 = (s0[1] - s0[2] - s0[3]) + bias;
    float4 y10 = (s1[0] + s1[1] + s1[2]) + bias;
    float4 y11 = (s1[1] - s1[2] - s1[3]) + bias;

    uint tileY = tileIdx / nTilesW;
    uint tileX = tileIdx - tileY * nTilesW;
    uint py = tileY * 2u;
    uint px = tileX * 2u;

#if OUT_MODE == 0
    YBuf.Store<float16_t4>((((py + 0u) * W + (px + 0u)) * C4 + c4) * 8u, float16_t4(max(0.0f, y00)));
    YBuf.Store<float16_t4>((((py + 0u) * W + (px + 1u)) * C4 + c4) * 8u, float16_t4(max(0.0f, y01)));
    YBuf.Store<float16_t4>((((py + 1u) * W + (px + 0u)) * C4 + c4) * 8u, float16_t4(max(0.0f, y10)));
    YBuf.Store<float16_t4>((((py + 1u) * W + (px + 1u)) * C4 + c4) * 8u, float16_t4(max(0.0f, y11)));
#elif OUT_MODE == 1
    uint i00 = ((py + 0u) * W + (px + 0u)) * C4 + c4;
    uint i01 = ((py + 0u) * W + (px + 1u)) * C4 + c4;
    uint i10 = ((py + 1u) * W + (px + 0u)) * C4 + c4;
    uint i11 = ((py + 1u) * W + (px + 1u)) * C4 + c4;
    y00 += float4(ResBuf.Load<float16_t4>(i00 * 8u));
    y01 += float4(ResBuf.Load<float16_t4>(i01 * 8u));
    y10 += float4(ResBuf.Load<float16_t4>(i10 * 8u));
    y11 += float4(ResBuf.Load<float16_t4>(i11 * 8u));
    YBuf.Store<float16_t4>(i00 * 8u, float16_t4(y00));
    YBuf.Store<float16_t4>(i01 * 8u, float16_t4(y01));
    YBuf.Store<float16_t4>(i10 * 8u, float16_t4(y10));
    YBuf.Store<float16_t4>(i11 * 8u, float16_t4(y11));
#else
    // PixelShuffle(2) + ReLU: weights & biases pre-ordered as [sy*2 + sx, co]!
    uint co4Count = C4 >> 2; // C_out / 4 (2, 4, or 8)
    uint sub = c4 / co4Count;
    uint co4 = c4 - sub * co4Count;
    uint sy = sub >> 1;
    uint sx = sub & 1u;
    uint W2 = W << 1;
    YBuf.Store<float16_t4>((((2u * (py + 0u) + sy) * W2 + (2u * (px + 0u) + sx)) * co4Count + co4) * 8u, float16_t4(max(0.0f, y00)));
    YBuf.Store<float16_t4>((((2u * (py + 0u) + sy) * W2 + (2u * (px + 1u) + sx)) * co4Count + co4) * 8u, float16_t4(max(0.0f, y01)));
    YBuf.Store<float16_t4>((((2u * (py + 1u) + sy) * W2 + (2u * (px + 0u) + sx)) * co4Count + co4) * 8u, float16_t4(max(0.0f, y10)));
    YBuf.Store<float16_t4>((((2u * (py + 1u) + sy) * W2 + (2u * (px + 1u) + sx)) * co4Count + co4) * 8u, float16_t4(max(0.0f, y11)));
#endif
}

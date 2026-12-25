// NHWC Depthwise 7x7 + Bias (FP16 SM 6.2)
// X, Y: [H, W, C], WBuf: [49, C], BBuf: [C]; Dispatch: (W/8, H/8, C/32)
cbuffer Params : register(b0) { uint H; uint W; uint C; uint pad0; };

ByteAddressBuffer XBuf : register(t0);
ByteAddressBuffer WBuf : register(t1);
ByteAddressBuffer BBuf : register(t2);
RWByteAddressBuffer YBuf : register(u0);

groupshared float16_t2 tileS[14][14][16];

[numthreads(16, 8, 1)]
void main(uint3 gtid : SV_GroupThreadID, uint3 gid : SV_GroupID) {
    uint tx = gtid.x; // 0..15 -> 32 channels (16 half2 = 64B coalesced)
    uint ty = gtid.y; // 0..7  -> 8 X cols
    uint C2 = C >> 1;
    uint c2 = gid.z * 16u + tx;
    int x0 = int(gid.x * 8u) - 3;
    int y0 = int(gid.y * 8u) - 3;

    for (uint p = ty; p < 196u; p += 8u) {
        uint sy = p / 14u;
        uint sx = p - sy * 14u;
        int gy = y0 + int(sy);
        int gx = x0 + int(sx);
        float16_t2 v = float16_t2(0, 0);
        if (gy >= 0 && gy < int(H) && gx >= 0 && gx < int(W)) {
            v = XBuf.Load<float16_t2>(((uint(gy) * W + uint(gx)) * C2 + c2) * 4u);
        }
        tileS[sy][sx][tx] = v;
    }
    GroupMemoryBarrierWithGroupSync();

    uint gxOut = gid.x * 8u + ty;
    uint gyBase = gid.y * 8u;
    float16_t2 bias = BBuf.Load<float16_t2>(c2 * 4u);

    float16_t2 acc[8];
    [unroll] for (uint r = 0; r < 8u; r++) acc[r] = bias;

    [unroll]
    for (uint ky = 0; ky < 7u; ky++) {
        [unroll]
        for (uint kx = 0; kx < 7u; kx++) {
            float16_t2 w = WBuf.Load<float16_t2>(((ky * 7u + kx) * C2 + c2) * 4u);
            uint sx = ty + kx;
            [unroll]
            for (uint r = 0; r < 8u; r++) {
                acc[r] = mad(tileS[r + ky][sx][tx], w, acc[r]);
            }
        }
    }

    [unroll]
    for (uint r = 0; r < 8u; r++) {
        YBuf.Store<float16_t2>((((gyBase + r) * W + gxOut) * C2 + c2) * 4u, acc[r]);
    }
}

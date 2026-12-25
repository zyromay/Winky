// Winograd F(2x2, 3x3) Input Transform: V = B^T * d * B (FP16 SM 6.2)
// Supports any even H, W and any C multiple of 4 (16, 32, 64, 128, 192)!
// Dispatch: (((W/2)+3)/4, ((H/2)+3)/4, (C+63)/64)
cbuffer Params : register(b0) { uint H; uint W; uint C; uint pad0; };

ByteAddressBuffer XBuf : register(t0);
RWByteAddressBuffer VBuf : register(u0);

groupshared float16_t4 patchS[10][10][16];

[numthreads(16, 4, 4)]
void main(uint3 gtid : SV_GroupThreadID, uint3 gid : SV_GroupID) {
    uint tc = gtid.x; // 0..15 -> up to 64 channels
    uint tx = gtid.y; // 0..3  -> 4 tiles X
    uint ty = gtid.z; // 0..3  -> 4 tiles Y
    uint sIdx = ty * 4u + tx;

    uint C4 = C >> 2;
    uint c4 = gid.z * 16u + tc;
    bool validC = (c4 < C4);

    uint tileX0 = gid.x * 4u;
    uint tileY0 = gid.y * 4u;
    int px0 = int(tileX0 * 2u) - 1;
    int py0 = int(tileY0 * 2u) - 1;

    for (uint p = sIdx; p < 100u; p += 16u) {
        uint sy = p / 10u;
        uint sx = p - sy * 10u;
        int gy = py0 + int(sy);
        int gx = px0 + int(sx);
        float16_t4 v = float16_t4(0, 0, 0, 0);
        if (validC && gy >= 0 && gy < int(H) && gx >= 0 && gx < int(W)) {
            v = XBuf.Load<float16_t4>(((uint(gy) * W + uint(gx)) * C4 + c4) * 8u);
        }
        patchS[sy][sx][tc] = v;
    }
    GroupMemoryBarrierWithGroupSync();

    if (!validC) return;
    uint nTilesW = W >> 1;
    uint nTilesH = H >> 1;
    uint tileX = tileX0 + tx;
    uint tileY = tileY0 + ty;
    if (tileX >= nTilesW || tileY >= nTilesH) return;

    uint oy = ty * 2u, ox = tx * 2u;
    float4 d[4][4];
    [unroll]
    for (uint r = 0; r < 4u; r++)
        [unroll]
        for (uint c = 0; c < 4u; c++)
            d[r][c] = float4(patchS[oy + r][ox + c][tc]);

    float4 t[4][4];
    [unroll]
    for (uint j = 0; j < 4u; j++) {
        t[0][j] = d[0][j] - d[2][j];
        t[1][j] = d[1][j] + d[2][j];
        t[2][j] = d[2][j] - d[1][j];
        t[3][j] = d[1][j] - d[3][j];
    }

    uint nTiles = nTilesH * nTilesW;
    uint tileIdx = tileY * nTilesW + tileX;
    uint stride4 = nTiles * C4;
    uint base4 = tileIdx * C4 + c4;

    [unroll]
    for (uint i = 0; i < 4u; i++) {
        float4 v0 = t[i][0] - t[i][2];
        float4 v1 = t[i][1] + t[i][2];
        float4 v2 = t[i][2] - t[i][1];
        float4 v3 = t[i][1] - t[i][3];
        uint pBase = i * 4u;
        VBuf.Store<float16_t4>(((pBase + 0u) * stride4 + base4) * 8u, float16_t4(v0));
        VBuf.Store<float16_t4>(((pBase + 1u) * stride4 + base4) * 8u, float16_t4(v1));
        VBuf.Store<float16_t4>(((pBase + 2u) * stride4 + base4) * 8u, float16_t4(v2));
        VBuf.Store<float16_t4>(((pBase + 3u) * stride4 + base4) * 8u, float16_t4(v3));
    }
}

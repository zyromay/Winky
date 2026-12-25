// Small utility compute kernels for WinkyNet (FP16 SM 6.2)
// Entry points: im2col2x2, ps2_add, add_inplace, crop_sub

cbuffer Params : register(b0) { uint P0; uint P1; uint P2; uint P3; uint P4; uint P5; uint P6; uint P7; };

ByteAddressBuffer Src0 : register(t0);
ByteAddressBuffer Src1 : register(t1);
RWByteAddressBuffer Dst : register(u0);

// 1. im2col2x2: [H, W, D] -> [H/2, W/2, 4*D] in (ky*2+kx)*D + c order (for to_half Conv2d stride=2)
// P0=H, P1=W, P2=D; Dispatch((W/2)/8, (H/2)/8, D/4)? Better: 1D over half-pixels x D4
[numthreads(256, 1, 1)]
void im2col2x2(uint3 dtid : SV_DispatchThreadID) {
    uint H = P0, W = P1, D4 = P2 >> 2;
    uint Hh = H >> 1, Wh = W >> 1;
    uint total = Hh * Wh * D4;
    uint idx = dtid.x;
    if (idx >= total) return;
    uint d4 = idx % D4;
    uint pix = idx / D4;
    uint hx = pix % Wh;
    uint hy = pix / Wh;
    uint baseOut = pix * (D4 * 4u) + d4;
    uint y0 = hy * 2u, x0 = hx * 2u;
    Dst.Store2((baseOut + 0u * D4) * 8u, Src0.Load2(((y0 * W + x0) * D4 + d4) * 8u));
    Dst.Store2((baseOut + 1u * D4) * 8u, Src0.Load2(((y0 * W + x0 + 1u) * D4 + d4) * 8u));
    Dst.Store2((baseOut + 2u * D4) * 8u, Src0.Load2((((y0 + 1u) * W + x0) * D4 + d4) * 8u));
    Dst.Store2((baseOut + 3u * D4) * 8u, Src0.Load2((((y0 + 1u) * W + x0 + 1u) * D4 + d4) * 8u));
}

// 2. ps2_add: f[2y+sy, 2x+sx, c] += tmp[y, x, (sy*2+sx)*D + c] (for to_full PixelShuffle(2) + residual!)
// Src0 = tmp [H/2, W/2, 4*D], Dst = f [H, W, D] (in-place!)
// P0=H, P1=W, P2=D
[numthreads(256, 1, 1)]
void ps2_add(uint3 dtid : SV_DispatchThreadID) {
    uint H = P0, W = P1, D4 = P2 >> 2;
    uint Hh = H >> 1, Wh = W >> 1;
    uint total = Hh * Wh * D4;
    uint idx = dtid.x;
    if (idx >= total) return;
    uint d4 = idx % D4;
    uint pix = idx / D4;
    uint hx = pix % Wh;
    uint hy = pix / Wh;
    uint baseIn = pix * (D4 * 4u) + d4;
    uint y0 = hy * 2u, x0 = hx * 2u;
    [unroll]
    for (uint s = 0; s < 4u; s++) {
        uint sy = s >> 1, sx = s & 1u;
        uint dstIdx4 = ((y0 + sy) * W + (x0 + sx)) * D4 + d4;
        float16_t4 a = Dst.Load<float16_t4>(dstIdx4 * 8u);
        float16_t4 b = Src0.Load<float16_t4>((baseIn + s * D4) * 8u);
        Dst.Store<float16_t4>(dstIdx4 * 8u, a + b);
    }
}

// 3. add_inplace: Dst[i] = Src0[i] + Src1[i] (P0 = count of float16_t4 elements)
[numthreads(256, 1, 1)]
void add_inplace(uint3 dtid : SV_DispatchThreadID) {
    uint i = dtid.x;
    if (i >= P0) return;
    float16_t4 a = Src0.Load<float16_t4>(i * 8u);
    float16_t4 b = Src1.Load<float16_t4>(i * 8u);
    Dst.Store<float16_t4>(i * 8u, a + b);
}

// 4. crop_sub: copy [subH, subW, C] from Src0 [srcH, srcW, C] starting at (y0, x0)
// P0=srcW, P1=subH, P2=subW, P3=C, P4=y0, P5=x0
[numthreads(256, 1, 1)]
void crop_sub(uint3 dtid : SV_DispatchThreadID) {
    uint srcW = P0, subH = P1, subW = P2, C4 = P3 >> 2, y0 = P4, x0 = P5;
    uint total = subH * subW * C4;
    uint idx = dtid.x;
    if (idx >= total) return;
    uint c4 = idx % C4;
    uint pix = idx / C4;
    uint sx = pix % subW;
    uint sy = pix / subW;
    uint srcIdx4 = ((y0 + sy) * srcW + (x0 + sx)) * C4 + c4;
    Dst.Store2(idx * 8u, Src0.Load2(srcIdx4 * 8u));
}

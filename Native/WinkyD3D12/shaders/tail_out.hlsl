// Final Fine Tail Conv3x3 (Cin->3) + Exact Bilinear x4 Base from FP32 lr + Crop 16px + Optional 2x2 Avg (x2) + Uint8 NCHW Pack!
// XBuf: [subH, subW, Cin] FP16 NHWC (subH = outSubH_x4 + 32, subW = outSubW_x4 + 32; Cin = 8 or 16)
// WBuf: [3, 9, Cin] FP32 (tiny: <= 432 floats -> L1/constant cache)
// BBuf: [3] FP32
// LrBuf: [3, lrH, lrW] FP32 NCHW (original input tile 512x512)
// OutBuf: [3, fullOutH, fullOutW] UINT8 NCHW (packed 4 horizontal bytes per uint Store!)
//
// Params:
//   P0=subW, P1=Cin, P2=lrH, P3=lrW, P4=margin, P5=dstY0, P6=dstX0, P7=fullOutW
//   (also subOutH = P8, subOutW = P9, fullOutH = P10, scale = P11 -> 12 root constants!)
// Dispatch: ((subOutW / 4 + 7) / 8, (subOutH + 7) / 8, 1)
cbuffer Params : register(b0) {
    uint subW;
    uint Cin;
    uint lrH;
    uint lrW;
    uint margin;
    uint dstY0;    // destination Y offset in fullOut (at target scale: x4 or x2)
    uint dstX0;    // destination X offset in fullOut (at target scale: x4 or x2)
    uint fullOutW; // full output width at target scale (multiple of 4)
    uint subOutH;  // output height of this strip/quadrant at target scale
    uint subOutW;  // output width  of this strip/quadrant at target scale (multiple of 4)
    uint fullOutH; // full output height at target scale
    uint scale;    // 4 or 2
};

ByteAddressBuffer XBuf  : register(t0);
ByteAddressBuffer WBuf  : register(t1);
ByteAddressBuffer BBuf  : register(t2);
ByteAddressBuffer LrBuf : register(t3);
RWByteAddressBuffer OutBuf : register(u0);

float3 eval_x4_pixel(uint subY, uint subX, uint fullOy, uint fullOx) {
    // 1. Conv 3x3 (Cin -> 3) in FP32 from FP16 XBuf (Cin is 8 or 16 -> 2 or 4 float16_t4)
    uint C4 = Cin >> 2;
    float3 acc = float3(BBuf.Load<float>(0u), BBuf.Load<float>(4u), BBuf.Load<float>(8u));
    uint kStride4 = C4;
    uint chStride4 = 9u * C4;

    [unroll]
    for (uint ky = 0; ky < 3u; ky++) {
        uint py = subY + ky - 1u; // subY >= 16, always in bounds!
        [unroll]
        for (uint kx = 0; kx < 3u; kx++) {
            uint px = subX + kx - 1u;
            uint xBase4 = (py * subW + px) * C4;
            uint kOff4 = (ky * 3u + kx) * kStride4;
            for (uint c4 = 0; c4 < C4; c4++) {
                float4 xv = float4(XBuf.Load<float16_t4>((xBase4 + c4) * 8u));
                float4 w0 = WBuf.Load<float4>((0u * chStride4 + kOff4 + c4) * 16u);
                float4 w1 = WBuf.Load<float4>((1u * chStride4 + kOff4 + c4) * 16u);
                float4 w2 = WBuf.Load<float4>((2u * chStride4 + kOff4 + c4) * 16u);
                acc.x += dot(xv, w0);
                acc.y += dot(xv, w1);
                acc.z += dot(xv, w2);
            }
        }
    }

    // 2. Exact bilinear x4 base (align_corners=False, replicate border) from original FP32 lr
    float sy = (float(fullOy) + 0.5f) * 0.25f - 0.5f;
    float sx = (float(fullOx) + 0.5f) * 0.25f - 0.5f;
    int iy0 = int(floor(sy));
    int ix0 = int(floor(sx));
    float wy = sy - float(iy0);
    float wx = sx - float(ix0);
    uint y0 = uint(clamp(iy0, 0, int(lrH) - 1));
    uint y1 = uint(clamp(iy0 + 1, 0, int(lrH) - 1));
    uint x0 = uint(clamp(ix0, 0, int(lrW) - 1));
    uint x1 = uint(clamp(ix0 + 1, 0, int(lrW) - 1));

    float w00 = (1.0f - wy) * (1.0f - wx);
    float w01 = (1.0f - wy) * wx;
    float w10 = wy * (1.0f - wx);
    float w11 = wy * wx;
    uint hw = lrH * lrW;
    uint p00 = y0 * lrW + x0, p01 = y0 * lrW + x1, p10 = y1 * lrW + x0, p11 = y1 * lrW + x1;

    float3 base;
    base.x = w00 * LrBuf.Load<float>((0u * hw + p00) * 4u) + w01 * LrBuf.Load<float>((0u * hw + p01) * 4u)
           + w10 * LrBuf.Load<float>((0u * hw + p10) * 4u) + w11 * LrBuf.Load<float>((0u * hw + p11) * 4u);
    base.y = w00 * LrBuf.Load<float>((1u * hw + p00) * 4u) + w01 * LrBuf.Load<float>((1u * hw + p01) * 4u)
           + w10 * LrBuf.Load<float>((1u * hw + p10) * 4u) + w11 * LrBuf.Load<float>((1u * hw + p11) * 4u);
    base.z = w00 * LrBuf.Load<float>((2u * hw + p00) * 4u) + w01 * LrBuf.Load<float>((2u * hw + p01) * 4u)
           + w10 * LrBuf.Load<float>((2u * hw + p10) * 4u) + w11 * LrBuf.Load<float>((2u * hw + p11) * 4u);

    return acc + base;
}

uint to_u8(float v) {
    return uint(clamp(v * 255.0f + 0.5f, 0.0f, 255.0f));
}

[numthreads(8, 8, 1)]
void main(uint3 dtid : SV_DispatchThreadID) {
    uint ox4 = dtid.x; // in units of 4 horizontal output pixels
    uint oy  = dtid.y;
    if (oy >= subOutH || ox4 * 4u >= subOutW) return;

    uint ox0 = ox4 * 4u;
    uint packR = 0u, packG = 0u, packB = 0u;
    uint m4 = margin * 4u;

    // Real loops, with eval_x4_pixel in one place only: unrolled (20 copies) the driver took 8 s to compile this shader the
    // first time on a PC, against 0.3 s for all the others.
    uint sub = 4u / scale;          // x4 samples per output pixel and side: 1 at x4, 2 at x2 (exact 2x2 average)
    float share = sub == 2u ? 0.25f : 1.0f;
    [loop]
    for (uint k = 0; k < 4u; k++) {
        uint lx = ox0 + k;
        float3 rgb = 0.0f;
        [loop]
        for (uint n = 0; n < sub * sub; n++) {
            uint dy = n / sub, dx = n % sub;
            float3 v = eval_x4_pixel(16u + oy * sub + dy, 16u + lx * sub + dx,
                m4 + (dstY0 + oy) * sub + dy, m4 + (dstX0 + lx) * sub + dx);
            rgb = n == 0u ? v : rgb + v;
        }
        rgb *= share;
        uint sh = k * 8u;
        packR |= to_u8(rgb.x) << sh;
        packG |= to_u8(rgb.y) << sh;
        packB |= to_u8(rgb.z) << sh;
    }

    uint planeBytes = fullOutH * fullOutW;
    uint byteOff = (dstY0 + oy) * fullOutW + (dstX0 + ox0);
    OutBuf.Store(0u * planeBytes + byteOff, packR);
    OutBuf.Store(1u * planeBytes + byteOff, packG);
    OutBuf.Store(2u * planeBytes + byteOff, packB);
}

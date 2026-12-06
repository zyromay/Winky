"""Exports BiRefNet_lite to ONNX, replacing deform_conv2d with a version built on grid_sample.

Usage: python -I export_birefnet_onnx.py <code+weights folder> <output.onnx> [photo folder]
"""
import os
import shutil
import sys
import types

import numpy as np
import torch
import torch.nn.functional as F
import torchvision


def deform_conv2d_gs(input, offset, weight, bias=None, stride=(1, 1), padding=(0, 0), dilation=(1, 1), mask=None):
    """Modulated DCNv2: samples every kernel tap with grid_sample into an [N, C, H*kh, W*kw] image,
    then a conv with stride (kh, kw). One large tensor instead of the exporter's GatherND chains."""
    stride = torch.nn.modules.utils._pair(stride)
    padding = torch.nn.modules.utils._pair(padding)
    dilation = torch.nn.modules.utils._pair(dilation)
    assert stride == (1, 1) and dilation == (1, 1)
    n, c, h, w = input.shape
    out_c, _, kh, kw = weight.shape
    oh = h + 2 * padding[0] - (kh - 1)
    ow = w + 2 * padding[1] - (kw - 1)
    k = kh * kw
    # offset: [N, 2k, oh, ow] with (dy, dx) pairs per tap, in row-by-row kernel order.
    off = offset.view(n, k, 2, oh, ow)
    dy, dx = off[:, :, 0], off[:, :, 1]
    ki = torch.arange(kh, dtype=input.dtype).repeat_interleave(kw).view(1, k, 1, 1)
    kj = torch.arange(kw, dtype=input.dtype).repeat(kh).view(1, k, 1, 1)
    py = torch.arange(oh, dtype=input.dtype).view(1, 1, oh, 1)
    px = torch.arange(ow, dtype=input.dtype).view(1, 1, 1, ow)
    y = py - padding[0] + ki + dy  # [N, k, oh, ow]
    x = px - padding[1] + kj + dx
    # Normalized coordinates for grid_sample (align_corners=True): -1 = first pixel, 1 = last.
    gx = x * (2.0 / max(w - 1, 1)) - 1.0
    gy = y * (2.0 / max(h - 1, 1)) - 1.0
    grid = torch.stack((gx, gy), dim=-1)  # [N, k, oh, ow, 2]
    # Layout [N, oh, kh, ow, kw, 2] -> [N, oh*kh, ow*kw, 2]
    grid = grid.view(n, kh, kw, oh, ow, 2).permute(0, 3, 1, 4, 2, 5).reshape(n, oh * kh, ow * kw, 2)
    sampled = F.grid_sample(input, grid, mode="bilinear", padding_mode="zeros", align_corners=True)
    if mask is not None:
        m = mask.view(n, kh, kw, oh, ow).permute(0, 3, 1, 4, 2).reshape(n, 1, oh * kh, ow * kw)
        sampled = sampled * m
    return F.conv2d(sampled, weight, bias, stride=(kh, kw))


def unit_test():
    torch.manual_seed(0)
    for kh in (1, 3, 7):
        pad = kh // 2
        x = torch.randn(1, 8, 21, 17)
        wgt = torch.randn(5, 8, kh, kh)
        b = torch.randn(5)
        off = torch.randn(1, 2 * kh * kh, 21, 17) * 3
        msk = torch.rand(1, kh * kh, 21, 17) * 2
        ref = torchvision.ops.deform_conv2d(x, off, wgt, b, padding=pad, mask=msk)
        got = deform_conv2d_gs(x, off, wgt, b, padding=(pad, pad), mask=msk)
        print(f"k={kh}: max diff {(ref - got).abs().max().item():.2e}")


def load_model(code):
    package = os.path.join(os.path.dirname(os.path.abspath(__file__)), "pkg", "brn")
    os.makedirs(package, exist_ok=True)
    for name in ("birefnet.py", "BiRefNet_config.py"):
        shutil.copy(os.path.join(code, name), package)
    open(os.path.join(package, "__init__.py"), "w").close()
    sys.path.insert(0, os.path.dirname(package))
    from brn import birefnet as B
    from safetensors.torch import load_file

    model = B.BiRefNet(bb_pretrained=False)
    state = load_file(os.path.join(code, "model.safetensors"))
    missing, unexpected = model.load_state_dict(state, strict=False)
    print("missing", len(missing), "unexpected", len(unexpected))
    return model.eval(), B


def main():
    code, output = sys.argv[1], sys.argv[2]
    photos = sys.argv[3] if len(sys.argv) > 3 else None
    unit_test()
    model, B = load_model(code)
    x = torch.randn(1, 3, 1024, 1024)
    with torch.no_grad():
        ref = model(x)[-1]
        B.deform_conv2d = deform_conv2d_gs  # the name is bound in the BiRefNet module
        new = model(x)[-1]
    print("whole model, max sigmoid diff:", (ref.sigmoid() - new.sigmoid()).abs().max().item())

    class Wrapper(torch.nn.Module):
        def __init__(self, m):
            super().__init__()
            self.m = m

        def forward(self, input_image):
            return self.m(input_image)[-1]

    with torch.no_grad():
        torch.onnx.export(Wrapper(model), (x,), output, input_names=["input_image"], output_names=["output_image"],
                          opset_version=17, dynamo=False, do_constant_folding=True)
    print("exported", output, os.path.getsize(output) // 2**20, "MB")


if __name__ == "__main__":
    main()

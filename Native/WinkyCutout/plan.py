"""Compile the fixed BiRefNet-lite graph into typed dispatches. No ONNX at runtime except the weights."""
from collections import Counter
import hashlib
import math
from pathlib import Path
import sys

import numpy as np
import onnx
from onnx import numpy_helper, helper

if not __debug__:
    raise RuntimeError("The plan compiler requires Python assertions")

MODEL_SHA = "c5bde8d7e5c55213b6a09a2764a956239ff41140fc763c6d5e22cb2b319ec609"
model, folded, dest = map(Path, sys.argv[1:])
raw = model.read_bytes()
assert hashlib.sha256(raw).hexdigest() == MODEL_SHA
original = {i.name: i for i in onnx.load_from_string(raw).graph.initializer}
g = onnx.shape_inference.infer_shapes(onnx.load(folded)).graph
shapes = {v.name: tuple(d.dim_value for d in v.type.tensor_type.shape.dim)
          for v in [*g.input, *g.output, *g.value_info]}
const = {i.name: numpy_helper.to_array(i) for i in g.initializer}
nodes = list(g.node)
assert len(nodes) == 2093 and len(original) == 377
out = {i: n.output[0] for i, n in enumerate(nodes)}
out[-1] = g.input[0].name
ids = {v: k for k, v in out.items()}
shape = {i: shapes[v] for i, v in out.items()}
sizes = {i: math.prod(d) for i, d in shape.items()}
weights = {}
weight_count = 0
ops = []


# A node id marks a tensor reference. Everything else in a dispatch is a literal uint.
class Ref(int):
    pass


def src(i, k=0):
    return ids[nodes[i].input[k]]


def attr(i, key):
    return next(helper.get_attribute_value(a) for a in nodes[i].attribute if a.name == key)


def weight(i, k, conv=False):
    """Locate the original protobuf payload. No second copy of model data in the plan."""
    global weight_count
    name = nodes[i].input[k]
    if name not in original:
        j = ids[name]
        assert nodes[j].op_type == 'Cast'
        name = nodes[j].input[0]
    t = original[name]
    if name not in weights:
        blob = t.SerializeToString()
        offset = raw.index(blob) + blob.index(t.raw_data)
        data = const[name]
        assert raw[offset:offset+data.nbytes] == data.tobytes() == t.raw_data
        assert data.dtype in (np.float32, np.float16)
        n, c, r, s = data.shape if conv else (0, 0, 0, 0)
        assert r == s
        weights[name] = (weight_count, offset, data.size, data.itemsize, n, c, r)
        weight_count += (data.size + 3) & ~3
    assert bool(weights[name][4]) == conv
    return weights[name][0]


def emit(shader, groups, limit, dest, *args):
    assert len(args) <= 14 and groups > 0
    ops.append((shader, groups, max(1, min(65535, limit)), (Ref(dest), *args)))


ELEMENTS = ('Tiles', 'Merge', 'Windows', 'Unwindow', 'Add', 'Gate', 'Join', 'Resize', 'Point')


def element(shader, dest, a, *args, count=None):
    n = count or sizes[dest]
    emit('Element', (n + 127)//128, 16384, dest, Ref(a), n, *args,
         *([0] * (11-len(args))), ELEMENTS.index(shader))


def norm(i, a):
    assert nodes[i].op_type == 'LayerNormalization' and sizes[a] == sizes[i]
    _, m, c = shape[i]
    assert c % 32 == 0
    emit('Norm', m, 2048, i, Ref(a), c, weight(i, 1), weight(i, 2))


def matrix(i, a, dest=None, activation=0, residual=None, offset=0, stride=0,
           start=0, rows=None, sampled=False):
    # A = NHWC (implicit im2col for spatial convolution), B = [K, N].
    # Flags: 1 ReLU, 2 GELU, 3 residual, 4 no bias.
    conv = nodes[i].op_type == 'Conv'
    if conv:
        _, n, side, _ = shape[i]
        _, c, width, _ = shapes[nodes[i].input[0]]
        kernel = attr(i, 'kernel_shape')[0]
        step = attr(i, 'strides')[0]
        k = c * kernel * kernel
        if sampled:
            assert step == kernel
            c, kernel, step = k, 1, 1
        assert step in (1, 4) and (step == 1 or c == 3)
        assert width == side*step or sampled
        m = rows or side*side
    else:
        n = shape[i][-1]
        k = shapes[nodes[i].input[0]][-1]
        m = sizes[i]//n
        c, side, kernel, step = k, 0, 1, 1
    dest = i if dest is None else dest
    assert sizes[a] >= m*k if kernel == 1 else sizes[a] == width*width*c
    assert (start+m-1)*(stride or n)+offset+n <= sizes[dest]
    assert residual is None or sizes[residual] == m*n
    assert n % 4 == 0 or activation == 0
    w = weight(i, 1, conv)
    bias = weight(i, 2) if len(nodes[i].input) == 3 else 0
    if len(nodes[i].input) < 3:
        activation |= 4
    if n < 8:
        assert kernel == 1 and not sampled and start == offset == activation == 0
        element('Point', dest, a, k, n, w, bias)
        return
    assert c == 3 or c % 16 == 0
    gx = (n+63)//64
    groups = gx*((m+63)//64)
    emit('Gemm', groups, 600_000_000//(4096*k), dest, Ref(a), m, n, k, w, bias, activation,
         Ref(residual) if residual is not None else 0, side, c, kernel, stride or n,
         start*(stride or n)+offset, gx)


def swin(i):
    # Normalization, padded and cyclic window partition, QKV, scaled masked
    # attention, projection and reverse partition, then a two-layer residual MLP.
    base = src(i)
    norm(i, base)
    shift = 3 if nodes[i+3].op_type == 'Slice' else 0
    qkv = i + (12 if shift else 6)
    assert nodes[qkv].op_type == 'Gemm' and nodes[qkv+11+(3 if shift else 0)].op_type == 'Softmax'
    _, side, _, c = shape[i+1]
    padded = ((side+6)//7)*7
    heads = c//32
    assert shape[qkv] == (padded*padded, 3*c)
    if shift:
        # Verify the analytic wrap mask used by the Attention shader.
        name = nodes[qkv+12].input[1]
        if name not in const:
            name = nodes[ids[name]].input[0]
        windows = padded//7
        w = np.arange(windows**2)[:, None]
        t = np.arange(49)[None, :]
        regions = 2*((w//windows == windows-1) & (t//7 >= 4))
        regions += (w%windows == windows-1) & (t%7 >= 4)
        mask = (regions[:, :, None] != regions[:, None, :]) * -100
        assert np.array_equal(mask, const[name].reshape(-1, 49, 49))
    element('Windows', qkv-1, i, side, padded, c, shift)
    matrix(qkv, qkv-1)
    proj = qkv + (18 if shift else 15)
    assert nodes[proj].op_type == 'Gemm'
    emit('Attention', (padded//7)**2 * heads, 512, proj-1, Ref(qkv), heads, padded//7,
         weight(qkv+10, 1), shift)
    matrix(proj, proj-1)
    skip = proj + (13 if shift else 7)
    assert src(skip) == base and nodes[skip].op_type == 'Add'
    element('Unwindow', skip, proj, side, padded, c, shift, Ref(base))
    norm(skip+1, skip)
    matrix(skip+3, skip+1, dest=skip+9, activation=2)
    assert nodes[skip+13].op_type == 'Add' and src(skip+13) == skip
    matrix(skip+11, skip+9, dest=skip+13, activation=3, residual=skip)
    return skip+14


def pyramid(i):
    # Write all branches straight into the 1280-channel projection input.
    # The largest GridSample is 784 MiB. Only one strip of columns is ever live.
    base = src(i)
    _, c, side, _ = shape[base]
    assert c == 64 and nodes[i].op_type == 'GlobalAveragePool'
    target = i+108
    assert nodes[target].op_type == 'Concat'
    emit('Pool', c, 64, i, Ref(base), side*side)
    matrix(i+1, i, dest=i+2, activation=1)
    element('Join', target, i+2, 256, 1280, 1024, 1, count=side*side*256)
    for branch in range(4):
        j = i+4+26*branch
        assert src(j) == src(j+6) == src(j+22) == base
        assert nodes[j+22].op_type == 'GridSample' and src(target, 3-branch) == j+25
        kernel = attr(j, 'kernel_shape')[0]
        assert kernel*kernel == shape[j][1] == shape[j+6][1]//2
        # The folded grids are integer offsets from the kernel center.
        taps = np.arange(kernel**2)
        for node, offsets in [(j+9, taps//kernel), (j+14, taps%kernel)]:
            grid = const[nodes[node].input[0]].reshape(kernel**2, side)
            assert np.array_equal(grid, np.arange(side) + offsets[:, None] - kernel//2)
        matrix(j, base)
        matrix(j+6, base)
        strip = min(side*side, 2048 if kernel == 7 else 8192)
        scratch = j+23
        sizes[scratch] = strip*kernel*kernel*c
        assert side*side % strip == 0
        for start in range(0, side*side, strip):
            emit('Sample', strip*kernel*kernel//8, 8192, scratch, Ref(base), side,
                 kernel, start, Ref(j), Ref(j+6))
            matrix(j+24, scratch, dest=target, activation=1, stride=1280,
                   offset=(3-branch)*256, start=start, rows=strip, sampled=True)
    return target+1


def schedule():
    # Keep the input planar for the RGB tiling step. One channel-last copy feeds patch embedding.
    element('Tiles', 166, -1, 1024)
    i = 169
    while i < 2090:
        n = nodes[i]
        kind = n.op_type
        if kind == 'Reshape' and src(i) == -1:
            element('Tiles', i+3, -1, shape[i+3][2])
            i += 4
        elif kind == 'Conv':
            relu = nodes[i+1].op_type == 'Relu'
            matrix(i, src(i) if src(i) != -1 else 166, dest=i+int(relu), activation=int(relu))
            i += 1+int(relu)
        elif kind == 'Reshape' and nodes[i+1].op_type == 'Transpose':
            # Channel-last storage already includes this transpose.
            assert attr(i+1, 'perm') in ([0, 3, 1, 2], [0, 2, 1])
            assert sizes[i+1] == sizes[src(i)]
            aliases[i+1] = src(i)
            i += 2
        elif kind == 'Reshape' and nodes[i+1].op_type == 'Slice':
            assert nodes[i+7].op_type == 'Concat'
            _, side, _, c = shape[i]
            element('Merge', i+7, src(i), side, c)
            norm(i+9, i+7)
            matrix(i+10, i+9)
            i += 11
        elif kind == 'LayerNormalization':
            if nodes[i+2].op_type == 'Pad':
                i = swin(i)
            else:
                norm(i, src(i))
                i += 1
        elif kind == 'Resize':
            source = src(i) if src(i) != -1 else 166
            element('Resize', i, source, shape[source][2], shape[i][2], shape[i][1])
            i += 1
        elif kind == 'Concat':
            off = 0
            assert attr(i, 'axis') == 1
            for name in n.input:
                j = ids[name]
                c = shape[j][1]
                element('Join', i, j, c, shape[i][1], off, 0, count=sizes[j])
                off += c
            assert off == shape[i][1]
            i += 1
        elif kind == 'GlobalAveragePool':
            i = pyramid(i)
        elif kind == 'Sigmoid':
            assert nodes[i+1].op_type == 'Mul' and src(i+1, 1) == i
            element('Gate', i+1, src(i+1), Ref(src(i)), shape[i+1][1])
            i += 2
        elif kind == 'Add':
            assert sizes[i] == sizes[src(i)] == sizes[src(i, 1)]
            element('Add', i, src(i), Ref(src(i, 1)))
            i += 1
        else:
            raise ValueError((i, kind))
    # Delay the high-resolution branch. Sample and project directly, without
    # materializing the 384 MiB resized tensor or the 480 MiB concatenation.
    matrix(167, 166)
    matrix(168, 167)
    emit('Output', 1024**2//64, 4096, 2092, Ref(2089), Ref(168), weight(2092, 1, True), weight(2092, 2))


def allocate():
    uses = {-1: [0]}
    for index, (_, _, _, args) in enumerate(ops):
        for arg in args[1:]:
            if isinstance(arg, Ref):
                uses[aliases.get(arg, arg)].append(index)
        uses.setdefault(args[0], []).append(index)
    # Largest first, first fit into holes between buffers with overlapping live intervals.
    offsets = {}
    for key in sorted(uses, key=lambda a: -sizes[a]):
        lo, hi = uses[key][0], uses[key][-1]
        busy = sorted((p, p+sizes[j]) for j, p in offsets.items()
                      if uses[j][0] <= hi and uses[j][-1] >= lo)
        pos = 0
        for start, stop in busy:
            if pos + sizes[key] <= start:
                break
            pos = max(pos, (stop+63) & ~63)
        offsets[key] = pos
    return offsets, max(p+sizes[j] for j, p in offsets.items())


aliases = {}
schedule()
offsets, capacity = allocate()
assert len(weights) == len(original) and len(ops) == 544
assert capacity + weight_count < 180*1024*1024
print('MiB:', capacity/262144, 'scratch,', weight_count/262144, 'weights')
print(len(ops), Counter(op[0] for op in ops))
shaders = sorted(set(op[0] for op in ops))
with dest.open('w') as f:
    print('// Generated by plan.py. Offsets and capacities in floats except ONNX file offsets.', file=f)
    print('enum Shader {', ', '.join(shaders), ', Count };', file=f)
    print(f'constexpr unsigned capacity={capacity}, weights={weight_count}, input={offsets[-1]}, output={offsets[2092]};', file=f)
    print('constexpr Weight tensors[] = {', file=f)
    for w in weights.values():
        print('    {'+', '.join(map(str, w))+'},', file=f)
    print('};\nconstexpr Op plan[] = {', file=f)
    for shader, groups, limit, args in ops:
        values = [offsets[aliases.get(x, x)] if isinstance(x, Ref) else x for x in args]
        print('    {%s, %d, %d, %d, %d, {%s}},' %
              (shader, groups, limit, args[0], sizes[args[0]], ', '.join(map(str, values))), file=f)
    print('};', file=f)
dest.with_suffix('.entries').write_text('\n'.join(shaders))

"""Compare a WARP diagnostic trace against ONNX Runtime CPU and check every output pixel.

Usage: python validate.py build_dir input.raw reference.raw output.raw trace.bin
"""
from pathlib import Path
import re
import sys
import numpy as np
import onnx
from onnx import helper, numpy_helper
import onnxruntime as ort

root, image, reference, output, trace = map(Path, sys.argv[1:])
model = onnx.shape_inference.infer_shapes(onnx.load(root/'folded.onnx'))
graph = model.graph
shapes = {v.name: tuple(d.dim_value for d in v.type.tensor_type.shape.dim)
          for v in [*graph.value_info, *graph.output]}
rows = re.findall(r'    \{(\w+), \d+, \d+, (\d+), (\d+), \{', (root/'plan.h').read_text())
# Compare the last write of every tensor, after all slices of a concatenation.
# The transient Sample buffers are strips. Validate their consumers instead.
tasks = {int(k): (op, int(size)) for op, k, size in rows if op != 'Sample'}
graph.initializer.append(numpy_helper.from_array(np.array([-1], dtype=np.int64), 'flatshape'))
for k, (op, size) in tasks.items():
    inp = graph.node[k].output[0]
    shape = shapes[inp]
    assert np.prod(shape) == size
    idx = np.arange(128, dtype=np.int64)*(size-1)//127
    if len(shape) == 4 and not (graph.node[k].op_type == 'Concat' and graph.node[k].attribute[0].i == -1):
        _, channels, height, width = shape
        idx = idx%channels*height*width+idx//channels
    name = 'tr'+str(k)
    graph.initializer.append(numpy_helper.from_array(idx, name+'idx'))
    graph.node.append(helper.make_node('Reshape', [inp, 'flatshape'], [name+'flat']))
    graph.node.append(helper.make_node('Gather', [name+'flat', name+'idx'], [name]))
    graph.output.append(helper.make_tensor_value_info(name, onnx.TensorProto.FLOAT, [128]))

options = ort.SessionOptions()
options.enable_cpu_mem_arena = False
options.enable_mem_pattern = False
options.intra_op_num_threads = 3
session = ort.InferenceSession(model.SerializeToString(), options, providers=['CPUExecutionProvider'])
results = session.run(None, {'input_image': np.fromfile(image, np.float32).reshape(1, 3, 1024, 1024)})
records = np.fromfile(trace, dtype=[('id', '<u4'), ('values', '<f4', (128,))])
actual = {row['id']: row['values'] for row in records}
assert actual.keys() == tasks.keys()
errors = [(float(abs(actual[k]-ref).max()), k) for k, ref in zip(tasks, results[1:])]
print(len(errors), 'intermediate comparisons. Largest absolute error and node:', max(errors))
assert all(e < .01 for e, _ in errors)

def mask(path):
    x = np.fromfile(path, np.float32).astype(np.float64)
    assert x.size == 1024**2 and np.isfinite(x).all()
    return 255/(1+np.exp(-x))


d = abs(mask(reference)-mask(output))
print('Mask max, mean, >1, >3:', d.max(), d.mean(), (d > 1).sum(), (d > 3).sum())
assert d.max() <= 1

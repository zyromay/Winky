"""Fold shape arithmetic on CPU. Keep FP16 weights and casts in the graph."""
from pathlib import Path
import sys
import numpy as np
import onnx
from onnx import helper, numpy_helper, TensorProto as T
import onnxruntime as ort

src, dst = map(Path, sys.argv[1:])
model = onnx.load(src)
g = model.graph
weights = {i.name: i for i in g.initializer if i.data_type == T.FLOAT16}
casts = [n for n in g.node if n.op_type == 'Cast' and n.input[0] in weights]
# Hide casts from constant folding, including weights used in more than one stage.
for n in casts:
    g.node.remove(n)
    g.input.append(helper.make_tensor_value_info(n.output[0], T.FLOAT, weights[n.input[0]].dims))
for i in weights.values():
    g.initializer.remove(i)

tmp = dst.with_suffix('.tmp.onnx')
options = ort.SessionOptions()
options.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_BASIC
options.optimized_model_filepath = str(tmp)
options.log_severity_level = 3
ort.InferenceSession(model.SerializeToString(), options, providers=['CPUExecutionProvider'])
result = onnx.load(tmp)
tmp.unlink()
g = result.graph
names = {n.output[0] for n in casts}
for v in list(g.input):
    if v.name in names:
        g.input.remove(v)
g.initializer.extend(weights.values())
used = {x for n in g.node for x in n.input} | {x.name for x in g.output}
for n in reversed(casts):
    if n.output[0] in used:
        g.node.insert(0, n)
used = {x for n in g.node for x in n.input}
del g.value_info[:]
seen, alias = {}, {}
for i in list(g.initializer):
    if i.name not in used:
        g.initializer.remove(i)
    elif i.data_type != T.FLOAT16:
        a = numpy_helper.to_array(i)
        key = (i.data_type, tuple(i.dims), a.tobytes())
        if key in seen:
            alias[i.name] = seen[key]
            g.initializer.remove(i)
        else:
            seen[key] = i.name
for n in g.node:
    for j, x in enumerate(n.input):
        if x in alias:
            n.input[j] = alias[x]
for i in list(g.initializer):
    if i.data_type == T.FLOAT and len(i.raw_data) > 200_000:
        a = numpy_helper.to_array(i)
        half = a.astype(np.float16)
        if np.array_equal(half.astype(np.float32), a):
            name = i.name
            g.initializer.remove(i)
            g.initializer.append(numpy_helper.from_array(half, name+'_half'))
            g.node.insert(0, helper.make_node('Cast', [name+'_half'], [name], name=name+'_cast', to=T.FLOAT))
onnx.save(result, dst)

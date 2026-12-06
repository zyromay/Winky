"""half_weights.py <in.onnx> <out.onnx>: weights stored in FP16, math always in FP32 (one Cast per weight)."""
import sys, numpy as np, onnx
from onnx import numpy_helper, helper, TensorProto

model = onnx.load(sys.argv[1])
g = model.graph
casts, keep = [], []
for init in list(g.initializer):
    if init.data_type == TensorProto.FLOAT and np.prod(init.dims) >= 1024:
        arr = numpy_helper.to_array(init)
        half = numpy_helper.from_array(arr.astype(np.float16), init.name + "_fp16")
        keep.append(half)
        casts.append(helper.make_node("Cast", [half.name], [init.name], to=TensorProto.FLOAT, name=init.name + "_cast"))
        g.initializer.remove(init)
g.initializer.extend(keep)
for node in reversed(casts):
    g.node.insert(0, node)
onnx.save(model, sys.argv[2])
print(len(casts), "weights converted")

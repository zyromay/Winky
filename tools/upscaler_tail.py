import onnx, sys
from onnx import helper as h, TensorProto as T, numpy_helper as n
import numpy as np
# Usage: python tools/upscaler_tail.py original.onnx output.onnx [margin=32]   (never on a model that already has the tail)
# Adds to the x4 model: crop of the margin px context (margin*4 in x4 output), 0..255 bytes, and the 2x2 average for x2.
def tail(src, dst, kinds, margin=32, usable=None):
    m = onnx.load(src); g = m.graph; hr = g.output[0].name
    crop = margin * 4
    dims = g.input[0].type.tensor_type.shape.dim
    h_in = dims[2].dim_value if len(dims) == 4 and dims[2].dim_value > 0 else None
    w_in = dims[3].dim_value if len(dims) == 4 and dims[3].dim_value > 0 else None
    out_dims = g.output[0].type.tensor_type.shape.dim
    h_hr = out_dims[2].dim_value if len(out_dims) == 4 and out_dims[2].dim_value > 0 else None
    w_hr = out_dims[3].dim_value if len(out_dims) == 4 and out_dims[3].dim_value > 0 else None
    def c(name, a): g.initializer.append(n.from_array(a, name))
    c("t_255", np.array(255, np.float32)); c("t_half", np.array(.5, np.float32)); c("t_0", np.array(0, np.float32))
    core_name = hr
    if crop > 0:
        c("t_start", np.array([crop, crop], np.int64)); c("t_end", np.array([-crop, -crop], np.int64)); c("t_axes", np.array([2, 3], np.int64))
        g.node.append(h.make_node("Slice", [hr, "t_start", "t_end", "t_axes"], ["t_core"], name="t_slice"))
        core_name = "t_core"
    del g.output[:]
    for k in kinds:
        x = core_name
        if k == 2:
            g.node.append(h.make_node("AveragePool", [x], ["t_avg"], kernel_shape=[2, 2], strides=[2, 2], name="t_pool")); x = "t_avg"
        g.node.append(h.make_node("Mul", [x, "t_255"], [f"t_m{k}"], name=f"t_mul{k}"))
        g.node.append(h.make_node("Add", [f"t_m{k}", "t_half"], [f"t_a{k}"], name=f"t_add{k}"))
        g.node.append(h.make_node("Clip", [f"t_a{k}", "t_0", "t_255"], [f"t_c{k}"], name=f"t_clip{k}"))
        g.node.append(h.make_node("Cast", [f"t_c{k}"], [f"x{k}"], to=T.UINT8, name=f"t_cast{k}"))
        if usable is not None:
            oh = ow = usable * k
        else:
            oh = ((h_hr - 2 * crop) // (4 // k)) if h_hr else ((h_in - 2 * margin) * k if h_in else None)
            ow = ((w_hr - 2 * crop) // (4 // k)) if w_hr else ((w_in - 2 * margin) * k if w_in else None)
        g.output.append(h.make_tensor_value_info(f"x{k}", T.UINT8, [1, 3, oh, ow]))
    onnx.checker.check_model(m); onnx.save(m, dst)
assert len(sys.argv) in (3, 4, 5)
tail(sys.argv[1], sys.argv[2], [2, 4], int(sys.argv[3]) if len(sys.argv) >= 4 else 32, int(sys.argv[4]) if len(sys.argv) == 5 else None)

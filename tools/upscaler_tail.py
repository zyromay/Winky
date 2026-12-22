import onnx, sys
from onnx import helper as h, TensorProto as T, numpy_helper as n
import numpy as np
# Usage: python tools/upscaler_tail.py original.onnx output.onnx   (never on a model that already has the tail)
# Adds to the x4 model: crop of the 32 px context, 0..255 bytes, and optionally the 2x2 average for x2.
def tail(src, dst, kinds):
    m=onnx.load(src); g=m.graph; hr=g.output[0].name
    def c(name,a): g.initializer.append(n.from_array(a,name))
    c("t_start",np.array([128,128],np.int64)); c("t_end",np.array([-128,-128],np.int64)); c("t_axes",np.array([2,3],np.int64))
    c("t_255",np.array(255,np.float32)); c("t_half",np.array(.5,np.float32)); c("t_0",np.array(0,np.float32))
    g.node.append(h.make_node("Slice",[hr,"t_start","t_end","t_axes"],["t_core"],name="t_slice"))
    del g.output[:]
    for k in kinds:
        x="t_core"
        if k==2:
            g.node.append(h.make_node("AveragePool",[x],["t_avg"],kernel_shape=[2,2],strides=[2,2],name="t_pool")); x="t_avg"
        g.node.append(h.make_node("Mul",[x,"t_255"],[f"t_m{k}"],name=f"t_mul{k}"))
        g.node.append(h.make_node("Add",[f"t_m{k}","t_half"],[f"t_a{k}"],name=f"t_add{k}"))
        g.node.append(h.make_node("Clip",[f"t_a{k}","t_0","t_255"],[f"t_c{k}"],name=f"t_clip{k}"))
        g.node.append(h.make_node("Cast",[f"t_c{k}"],[f"x{k}"],to=T.UINT8,name=f"t_cast{k}"))
        g.output.append(h.make_tensor_value_info(f"x{k}",T.UINT8,[1,3,None,None]))
    onnx.checker.check_model(m); onnx.save(m,dst)
assert len(sys.argv)==3
tail(sys.argv[1],sys.argv[2],[2,4])

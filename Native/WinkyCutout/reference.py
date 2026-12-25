"""Generate deterministic, edge-sensitive probe samples using the unmodified model on CPU."""
from pathlib import Path
import sys
import numpy as np
import onnxruntime as ort

y, x = np.indices((1024, 1024))
inside = (x-512)**2 + (y-512)**2 < 316**2
noise = ((x*13 + y*17) % 31) - 15
red = np.where(inside, 164+x//16, 40+y//16)
green = np.where(inside, 42+y//16, 108+x//16)
blue = np.where(inside, 26+y//16, 208-y//16)
data = np.stack([red, green, blue]) + noise
image = ((data.astype(np.float32)/255 - np.array([.485,.456,.406], np.float32)[:,None,None])
         / np.array([.229,.224,.225], np.float32)[:,None,None])
options = ort.SessionOptions()
options.enable_cpu_mem_arena = False
options.intra_op_num_threads = 3
session = ort.InferenceSession(sys.argv[1], options, providers=['CPUExecutionProvider'])
logits = session.run(None, {'input_image': image[None]})[0].ravel()
alpha = 255/(1+np.exp(-logits.astype(np.float64)))
assert np.isfinite(alpha).all() and (alpha < 1).sum() > 200000 and (alpha > 254).sum() > 100000
# Include both a uniform grid and points where a small numerical error has the largest effect.
grid = np.arange(16, 1024, 32)
edges = np.argsort(abs(alpha-127.5), kind='stable')[:512]
indices = np.r_[(grid[:,None]*1024+grid).ravel(), edges]
samples = (indices.astype('<u4') << 8) | np.rint(alpha[indices]).astype('<u4')
samples.tofile(Path(sys.argv[2]))
print('Samples:', len(indices), 'soft edge samples:', (abs(alpha[indices]-127.5)<100).sum())

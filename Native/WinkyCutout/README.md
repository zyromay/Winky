# WinkyCutout

Windows x64, D3D12 feature level 12.0, Shader Model 6.0. All arithmetic and
activations are FP32. The DLL contains the execution plan and DXIL. At open
the caller checks the SHA-256 of the existing BiRefNet-lite.onnx and passes
the same bytes to the loader. No second weights file is distributed.

## Rebuild

The normal .NET build copies the prebuilt DLL and embeds probe.bin in Winky.Core.
To regenerate them use the Windows SDK (DXC), MinGW-w64 g++ and Python with
onnx 1.23.2, onnxruntime 1.32.0 and numpy 2.5.4. Run from this directory.

~~~powershell
.\build.ps1 -Python python -Build .\obj -Diagnostics
~~~

The offline compiler is specific to this exact export and folded graph order.
It verifies the source hash, shapes, casts, weights, deformable convolution
grids and shifted window masks. Changing the model requires checking the plan
again, regenerating the probe and updating the expected model hash in Core
and the release script. The folded graph is only a build artifact.

The schedule uses NHWC tensors in one arena. Reshapes are aliases. Shift,
padding and reverse partition are fused into the window kernels. Attention
uses a workgroup per window and head. Matrix kernels tile 64 by 64 outputs
across 128 threads with real loops to keep cold shader compilation fast,
including implicit spatial convolutions. Each sampled strip goes straight
into a projection that writes its part of the final concatenation. The
full-resolution branch runs last. Its final projection reads interpolated
values directly. Allocation uses first fit in descending buffer-size order
with inclusive live intervals. Offsets are measured in floats.

Up to seven workers build the compute pipelines in parallel while two workers
prepare the next chunks of FP32 weights. Each upload fits in the same 12 MiB
staging buffer used for input. Integrated adapters have a quarter of the
discrete GPU work limit per submission and flush synchronously.

Each submission packs dispatches up to a bounded work budget with explicit
UAV barriers between dependent operations. Three command allocators let the
CPU prepare upcoming work while the discrete GPU runs. A fence protects
allocator reuse, readback and cancellation, with a five-second timeout and
device removal checks. To measure cold driver compilation per shader, compile
check.cpp with `-DWINKY_TRACE -DWINKY_COLD`.
A timeout with an outstanding submission leaves that engine quarantined until
process exit. Check the adapter memory counters before interpreting speed.

## Validate

Use an NCHW float32 input and raw float32 reference logits from the original
model on CPU. The standalone executable defaults to WARP. With diagnostics
enabled the separate DLL **inside obj** is also WARP only.

~~~powershell
$model = '..\..\Models\BiRefNet-lite.onnx'
.\obj\check.exe $model in1.raw out.raw trace.bin
python validate.py obj in1.raw ref_cpu1.raw out.raw trace.bin
~~~

The trace compares 128 elements at each of 367 materialized outputs and every
pixel of the final sigmoid mask. It checks transient deformable samples via
their projected results. The trace adds readbacks, so omit the final argument
for software timing. Only after WARP validation, on an idle test GPU with
adequate memory, replace trace.bin with gpu followed by a run count. The
hardware diagnostic stops if a submission takes over 45 ms. Never use the
folded or instrumented graph with DirectML.

## Runtime selection

The first cutout on an eligible GPU checks 1,536 CPU reference
samples, including 512 near the subject edge. The choice is specific to the
adapter, driver, model and compute DLL. Memory pressure defers the decision.
Calibration never runs DirectML or an extra warm-up pass. The time limits
are one second on discrete GPUs with room for DirectML, two seconds on
other discrete GPUs and 3.5 seconds on integrated graphics. These are
policy limits. When memory readings show less than 5.5 GiB of headroom,
fallback goes straight to CPU.
The native engine shares AiSession.Gate and the idle timer with the ONNX
sessions and the upscaler. It has no startup probe of its own.

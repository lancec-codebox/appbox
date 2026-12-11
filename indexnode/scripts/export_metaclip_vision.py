"""Exports the MetaCLIP 2 B/32 image tower (facebook/metaclip-2-worldwide-b32) for the IndexNode clip step (2026-12-10).
There is no ONNX of it on the hub. The graph is get_image_features: pixel_values [n,3,224,224] float32 (already resized, cropped and normalised by the C# step)
-> image_embeds [n,512] (projected, NOT normalised: the step L2-normalises). The shipped file is fp16 weights with float32 inputs and outputs (onnxconverter_common keep_io_types),
the same shape as the SigLIP fp16 file the nodes used before. Prints the sha256 and size to pin in Models.MetaClipVision, and checks the fp16 graph against torch fp32 (cosine, on random input and on --image files).
Usage: python export_metaclip_vision.py OUT_DIR [--image a.jpg --image b.jpg]   (pip: torch, transformers>=4.49,<5, onnx, onnxscript, onnxruntime, onnxconverter-common, pillow)"""
import sys, os, hashlib, argparse
import numpy as np, torch
from transformers import AutoModel
REPO = "facebook/metaclip-2-worldwide-b32"
ap = argparse.ArgumentParser(); ap.add_argument("out"); ap.add_argument("--image", action="append", default=[]); a = ap.parse_args()
os.makedirs(a.out, exist_ok=True)
m = AutoModel.from_pretrained(REPO, torch_dtype=torch.float32).eval()
class V(torch.nn.Module):
    def __init__(s, m): super().__init__(); s.m = m
    def forward(s, x): return s.m.get_image_features(pixel_values=x)
v = V(m).eval(); x = torch.randn(3, 3, 224, 224)
p32 = os.path.join(a.out, "metaclip2-b32.vision_fp32.onnx"); p16 = os.path.join(a.out, "metaclip2-b32.vision_fp16.onnx")
torch.onnx.export(v, (x,), p32, input_names=["pixel_values"], output_names=["image_embeds"], dynamic_axes={"pixel_values": {0: "b"}, "image_embeds": {0: "b"}}, opset_version=17, dynamo=False)
import onnx
from onnxruntime.transformers import float16
mod = onnx.load(p32); onnx.save(float16.convert_float_to_float16(mod, keep_io_types=True, disable_shape_infer=True), p16)
import onnxruntime as ort
s = ort.InferenceSession(p16, providers=["CPUExecutableProvider"] if False else ["CPUExecutionProvider"])
def cos(a_, b_): a_ = a_ / np.linalg.norm(a_, axis=1, keepdims=True); b_ = b_ / np.linalg.norm(b_, axis=1, keepdims=True); return (a_ * b_).sum(1)
inputs = [x.numpy()]
if a.image:
    from PIL import Image
    mean = np.array([0.48145466, 0.4578275, 0.40821073], np.float32).reshape(3, 1, 1); std = np.array([0.26862954, 0.26130258, 0.27577711], np.float32).reshape(3, 1, 1)
    def prep(f):
        im = Image.open(f).convert("RGB"); w, h = im.size; sc = 224 / min(w, h); im = im.resize((max(224, round(w * sc)), max(224, round(h * sc))), Image.BICUBIC)
        w, h = im.size; l, t = (w - 224) // 2, (h - 224) // 2; im = im.crop((l, t, l + 224, t + 224))
        return ((np.asarray(im, np.float32).transpose(2, 0, 1) / 255.0) - mean) / std
    inputs.append(np.stack([prep(f) for f in a.image]))
for i, xin in enumerate(inputs):
    with torch.no_grad(): ref = v(torch.from_numpy(xin)).numpy()
    got = s.run(None, {"pixel_values": xin})[0]
    print("parity cos fp16-onnx vs torch fp32", "random" if i == 0 else "images", [round(float(c), 5) for c in cos(ref, got)])
h = hashlib.sha256(open(p16, "rb").read()).hexdigest()
print(f"FILE {os.path.basename(p16)} size {os.path.getsize(p16)} sha256 {h}")

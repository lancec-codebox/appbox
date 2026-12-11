"""Exports the MetaCLIP 2 B/32 text tower split in two (owner 2026-12-11): the transformer body (token embeddings + attention mask -> text_embeds, NOT normalised)
as metaclip2-b32.text_body_fp16.onnx (and a dynamic-int8 variant), and the token-embedding table as metaclip2-b32.token_embedding_fp16.bin (row-major fp16, 901629 x 512).
Usage: python export_metaclip_text.py OUT_DIR FULL_TEXT_ONNX   (parity is checked against the full text.onnx). pip: torch, transformers>=4.49,<5, onnx, onnxscript, onnxruntime, onnxconverter-common"""
import sys, os, hashlib, numpy as np, torch, onnx, onnxruntime as ort
from transformers import MetaClip2Model, AutoTokenizer
from onnxruntime.transformers import float16
from onnxruntime.quantization import quantize_dynamic, QuantType
from transformers.modeling_attn_mask_utils import _create_4d_causal_attention_mask, _prepare_4d_attention_mask
out, full = sys.argv[1], sys.argv[2]; os.makedirs(out, exist_ok=True)
name = "facebook/metaclip-2-worldwide-b32"
torch.set_grad_enabled(False); m = MetaClip2Model.from_pretrained(name).eval().requires_grad_(False); tk = AutoTokenizer.from_pretrained(name); t = m.text_model
class Body(torch.nn.Module):
    def forward(self, token_embeds, attention_mask):
        h = token_embeds + t.embeddings.position_embedding.weight.detach()[None, :77]
        causal = _create_4d_causal_attention_mask((1, 77), h.dtype, device=h.device)
        am = _prepare_4d_attention_mask(attention_mask, h.dtype)
        h = t.final_layer_norm(t.encoder(inputs_embeds=h, attention_mask=am, causal_attention_mask=causal).last_hidden_state)
        pos = attention_mask.sum(-1) - 1
        return m.text_projection(h[torch.arange(h.shape[0]), pos])
tab = t.embeddings.token_embedding.weight.detach().half().numpy(); assert tab.shape == (901629, 512), tab.shape
tp = os.path.join(out, "metaclip2-b32.token_embedding_fp16.bin"); tab.tofile(tp)
p32 = os.path.join(out, "text_body_fp32.onnx"); p16 = os.path.join(out, "metaclip2-b32.text_body_fp16.onnx"); p8 = os.path.join(out, "metaclip2-b32.text_body_int8.onnx")
x = torch.zeros(1, 77, 512); am = torch.ones(1, 77, dtype=torch.long)
torch.onnx.export(Body(), (x, am), p32, input_names=["token_embeds", "attention_mask"], output_names=["text_embeds"], opset_version=17, dynamo=False)
def constants_to_initializers(path):
    # torch.onnx.export leaves the weights as Constant nodes; quantize_dynamic only quantizes initializers
    mm = onnx.load(path); keep = []
    for n in mm.graph.node:
        if n.op_type == "Constant" and n.attribute[0].name == "value" and onnx.numpy_helper.to_array(n.attribute[0].t).size > 1:
            t = n.attribute[0].t; t.name = n.output[0]; mm.graph.initializer.append(t)
        else: keep.append(n)
    del mm.graph.node[:]; mm.graph.node.extend(keep); onnx.save(mm, path)
constants_to_initializers(p32)
onnx.save(float16.convert_float_to_float16(onnx.load(p32), keep_io_types=True, disable_shape_infer=True), p16)
mm32 = onnx.load(p32); mm_nodes = [n.name for n in mm32.graph.node if n.op_type == "MatMul"]
variants = {"int8 per-tensor": dict(), "int8 per-channel": dict(per_channel=True), "int8 per-channel, last MatMul fp32": dict(per_channel=True, nodes_to_exclude=mm_nodes[-1:]), "int8 per-channel, last 2 layers fp32": dict(per_channel=True, nodes_to_exclude=mm_nodes[-8:])}
for k, kw in variants.items(): quantize_dynamic(p32, p8 + "." + k.replace(" ", "_").replace(",", "") + ".onnx", weight_type=QuantType.QInt8, **kw)
def weight_only_int8(src, dst):
    # every 2-D MatMul weight initializer (>= 64k elements) -> int8 + per-output-channel float32 scale + DequantizeLinear; activations stay float32
    mm = onnx.load(src); inits = {i.name: i for i in mm.graph.initializer}; new = []; done = 0
    for n in list(mm.graph.node):
        if n.op_type != "MatMul" or n.input[1] not in inits: continue
        w = onnx.numpy_helper.to_array(inits[n.input[1]])
        if w.ndim != 2 or w.size < 65536: continue
        sc = np.maximum(np.abs(w).max(0), 1e-12) / 127.0; q = np.clip(np.round(w / sc), -127, 127).astype(np.int8); nm = n.input[1]
        mm.graph.initializer.remove(inits[nm]); mm.graph.initializer.extend([onnx.numpy_helper.from_array(q, nm + "_q"), onnx.numpy_helper.from_array(sc.astype(np.float32), nm + "_s")])
        dq = onnx.helper.make_node("DequantizeLinear", [nm + "_q", nm + "_s"], [nm + "_dq"], axis=1, name=nm + "_dql")
        idx = list(mm.graph.node).index(n); mm.graph.node.insert(idx, dq); n.input[1] = nm + "_dq"; done += 1
    onnx.save(mm, dst); print("weight-only int8 matmuls", done)
weight_only_int8(p32, p8)
# int8 token table: one row = 4-byte float32 scale + 512 int8 (516 bytes), row i at byte 516*i, no header
tf = tab.astype(np.float32); sc = np.maximum(np.abs(tf).max(1), 1e-12) / 127.0
q8 = np.clip(np.round(tf / sc[:, None]), -127, 127).astype(np.int8)
tp8 = os.path.join(out, "metaclip2-b32.token_embedding_int8.bin")
with open(tp8, "wb") as fo:
    for a in range(0, len(tf), 65536): fo.write(np.concatenate([sc[a:a+65536].astype("<f4").view(np.uint8).reshape(-1, 4), q8[a:a+65536].view(np.uint8)], 1).tobytes())
del tf, q8
qs = ["a cat on a sofa","two people kissing in the rain","a woman crying at a funeral","a man driving a car at night","sunset over the ocean","a wedding ceremony","a fight in a hospital corridor","children playing in a park","a bowl of ramen","a car chase through the city","a snowy mountain village","a doctor in a white coat","a birthday party with a cake","a girl reading a book by a window","soldiers marching in a field","a king sitting on a throne","a dog running on the beach","a rooftop at night with neon lights","a classroom full of students","an old man fishing on a lake","a couple dancing","a letter on a wooden table","a cherry blossom street","a police interrogation room","a luxury hotel lobby","a courtyard in ancient China","a tearful goodbye at a train station","a woman in a red dress","a gun pointed at someone","a family dinner table",
"雨中接吻的两个人","医院走廊里的打斗","一个女人在葬礼上哭泣","夜晚开车的男人","海上日落","婚礼现场","古代宫殿里的皇帝","樱花盛开的街道","火车站的告别","红衣女子","餐桌旁的一家人","教室里的学生","雪中的村庄","办公室里的争吵","海边奔跑的狗","一碗拉面","黑夜里的追车","雨夜的霓虹街头","穿白大褂的医生","生日蛋糕"]
enc = tk(qs, padding="max_length", max_length=77, truncation=True, return_tensors="np")
ids, mask = enc["input_ids"].astype(np.int64), enc["attention_mask"].astype(np.int64)
so = ort.SessionOptions(); so.intra_op_num_threads = 4
sf = ort.InferenceSession(full, so, providers=["CPUExecutionProvider"]); sb = {k: ort.InferenceSession(p, so, providers=["CPUExecutionProvider"]) for k, p in [("fp32", p32), ("fp16", p16), ("int8", p8)]}
tabf = np.fromfile(tp, dtype=np.float16).reshape(-1, 512)
def cos(a, b): return float((a * b).sum() / (np.linalg.norm(a) * np.linalg.norm(b)))
res = {k: [] for k in sb}; res["fp16 body + int8 table"] = []; res["int8 body + int8 table"] = []; vecs = []
raw8 = np.fromfile(tp8, dtype=np.uint8).reshape(-1, 516)
def row8(i): r = raw8[i]; return r[:4].view("<f4")[0] * r[4:].view(np.int8).astype(np.float32)
for i in range(len(qs)):
    ref = sf.run(None, {"input_ids": ids[i:i+1], "attention_mask": mask[i:i+1]})[0][0]
    te = tabf[ids[i]].astype(np.float32)[None]
    te8 = np.stack([row8(j) for j in ids[i]])[None]
    res["fp16 body + int8 table"].append(cos(ref, sb["fp16"].run(None, {"token_embeds": te8, "attention_mask": mask[i:i+1]})[0][0]))
    res["int8 body + int8 table"].append(cos(ref, sb["int8"].run(None, {"token_embeds": te8, "attention_mask": mask[i:i+1]})[0][0]))
    for k, s in sb.items(): res[k].append(cos(ref, s.run(None, {"token_embeds": te, "attention_mask": mask[i:i+1]})[0][0]))
for k in []:
    vp = p8 + "." + k.replace(" ", "_").replace(",", "") + ".onnx"; sv = ort.InferenceSession(vp, so, providers=["CPUExecutionProvider"]); r = []
    for i in range(len(qs)): r.append(cos(sf.run(None, {"input_ids": ids[i:i+1], "attention_mask": mask[i:i+1]})[0][0], sv.run(None, {"token_embeds": tabf[ids[i]].astype(np.float32)[None], "attention_mask": mask[i:i+1]})[0][0]))
    print("variant", k, "size", os.path.getsize(vp), "min %.5f mean %.5f" % (min(r), sum(r) / len(r)))
for k, v in res.items(): print("parity", k, "min %.5f mean %.5f" % (min(v), sum(v) / len(v)), "n", len(v))
for p in (tp, tp8, p16, p8): print("FILE", os.path.basename(p), os.path.getsize(p), hashlib.sha256(open(p, "rb").read()).hexdigest())
os.remove(p32)

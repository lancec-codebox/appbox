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
onnx.save(float16.convert_float_to_float16(onnx.load(p32), keep_io_types=True, disable_shape_infer=True), p16)
quantize_dynamic(p32, p8, weight_type=QuantType.QInt8)
qs = ["a cat on a sofa","two people kissing in the rain","a woman crying at a funeral","a man driving a car at night","sunset over the ocean","a wedding ceremony","a fight in a hospital corridor","children playing in a park","a bowl of ramen","a car chase through the city","a snowy mountain village","a doctor in a white coat","a birthday party with a cake","a girl reading a book by a window","soldiers marching in a field","a king sitting on a throne","a dog running on the beach","a rooftop at night with neon lights","a classroom full of students","an old man fishing on a lake","a couple dancing","a letter on a wooden table","a cherry blossom street","a police interrogation room","a luxury hotel lobby","a courtyard in ancient China","a tearful goodbye at a train station","a woman in a red dress","a gun pointed at someone","a family dinner table",
"雨中接吻的两个人","医院走廊里的打斗","一个女人在葬礼上哭泣","夜晚开车的男人","海上日落","婚礼现场","古代宫殿里的皇帝","樱花盛开的街道","火车站的告别","红衣女子","餐桌旁的一家人","教室里的学生","雪中的村庄","办公室里的争吵","海边奔跑的狗","一碗拉面","黑夜里的追车","雨夜的霓虹街头","穿白大褂的医生","生日蛋糕"]
enc = tk(qs, padding="max_length", max_length=77, truncation=True, return_tensors="np")
ids, mask = enc["input_ids"].astype(np.int64), enc["attention_mask"].astype(np.int64)
so = ort.SessionOptions(); so.intra_op_num_threads = 4
sf = ort.InferenceSession(full, so, providers=["CPUExecutionProvider"]); sb = {k: ort.InferenceSession(p, so, providers=["CPUExecutionProvider"]) for k, p in [("fp32", p32), ("fp16", p16), ("int8", p8)]}
tabf = np.fromfile(tp, dtype=np.float16).reshape(-1, 512)
def cos(a, b): return float((a * b).sum() / (np.linalg.norm(a) * np.linalg.norm(b)))
res = {k: [] for k in sb}; vecs = []
for i in range(len(qs)):
    ref = sf.run(None, {"input_ids": ids[i:i+1], "attention_mask": mask[i:i+1]})[0][0]
    te = tabf[ids[i]].astype(np.float32)[None]
    for k, s in sb.items(): res[k].append(cos(ref, s.run(None, {"token_embeds": te, "attention_mask": mask[i:i+1]})[0][0]))
for k, v in res.items(): print("parity", k, "min %.5f mean %.5f" % (min(v), sum(v) / len(v)), "n", len(v))
for p in (tp, p16, p8): print("FILE", os.path.basename(p), os.path.getsize(p), hashlib.sha256(open(p, "rb").read()).hexdigest())
os.remove(p32)

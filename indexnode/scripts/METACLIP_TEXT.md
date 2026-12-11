# MetaCLIP 2 B/32 text tower, split for the check server and a Cloudflare Worker

Exported by `scripts/export_metaclip_text.py` (one-off; parity checked against the full text.onnx on 50 English + Chinese queries).

## Files (vidtest release, beside the vision model)
| file | bytes | sha256 | use |
|---|---|---|---|
| metaclip2-b32.text_body_int8.onnx | 38,815,881 | 9da50eac43649139562eb2f0af99b883f74fd5898ca724aeee4278796e33a27e | shipped body (fits a Worker: <45 MB) |
| metaclip2-b32.text_body_fp16.onnx | 76,337,926 | 72716fd15273be12867e496d2e7b717104faa34daaa098e0fd97079f9d99a1ec | fp16 alternative |
| metaclip2-b32.token_embedding_fp16.bin | 923,268,096 | 156859e356f8c9e56f961bd3537307c6d8249ea6a1eb326fdba2ffc71fbab251 | table, check server (memory-mapped) |
| metaclip2-b32.token_embedding_int8.bin | 465,240,564 | 952d48ec3cbcbc838523d293e4d25b86208e82e3946db30d34fa388021f58e80 | table, Worker (R2 byte ranges) |
| sentencepiece.bpe.model | (as in the store model folder) | | tokenizer model |

## Body
Inputs `token_embeds` float32 [1,77,512] and `attention_mask` int64 [1,77]; output `text_embeds` float32 [1,512], projected, NOT normalised (L2-normalise it). The body adds the position embeddings, runs the causal transformer, final layer norm, picks the hidden state at index sum(mask)-1 (the </s> token) and applies text_projection. int8 body = every 2-D MatMul weight (73 of them) as int8 + per-output-channel float32 scale through DequantizeLinear(axis=1); activations stay float32 (ORT dynamic quantization gave cosine 0.38: not usable).

## Token table (no header, fixed row size, row i at byte i * rowSize, 901,629 rows, id = row)
- fp16: row = 512 little-endian IEEE half (1024 bytes).
- int8: row = float32 LE scale (4 bytes) + 512 int8 (516 bytes); value = scale * int8.
Byte offset of token id t: fp16 t * 1024; int8 t * 516 (scale at t * 516, int8 values at t * 516 + 4 .. + 516). Files are 923,268,096 and 465,240,564 bytes. Code: `Clip.TokenRows` (Offset, Read over a range callback); test `A_range_read_of_the_token_rows...` in ClipSegmentTests.
A query fetches its <= 77 rows by byte range (one range per row, or one for the whole contiguous run where ids are adjacent).

## Parity vs the full fp32 text.onnx (50 queries, cosine, min / mean)
- body fp32 split, fp16 body, fp16 table: 1.00000 / 1.00000
- int8 body + fp16 table: 0.9995 / 0.9998
- fp16 body + int8 table: 0.9969 / 0.9997
- int8 body + int8 table: 0.9979 / 0.9996

## Tokenizer steps (reimplement in JS)
1. text = text.trim() (no other normalisation here; the sentencepiece model's own NFKC-style normaliser applies inside step 2).
2. Encode with the sentencepiece model (sentencepiece.bpe.model, XLM-R, unigram/BPE as stored; no BOS/EOS added by the encoder) to piece ids p.
3. Remap to the fairseq/XLM-R ids: id = (p == 0 ? 3 : p + 1)  (sentencepiece unk 0 -> 3, all others shifted by one).
4. ids = [0 (<s>)] + remapped, truncated to 76 tokens, then append 2 (</s>).
5. real = ids.length; pad with 1 (<pad>) to 77; attention_mask = 1 for the first real positions, 0 for the rest.
6. token_embeds = table rows of ids (pad rows too, they are masked), then run the body.

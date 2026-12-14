"""Compare reference exports. Requires Python numpy, tokenizers and onnxruntime."""
import json
import os
from pathlib import Path

os.environ["ORT_DISABLE_TELEMETRY"] = "1"

import numpy as np
import onnxruntime as ort
from tokenizers import Tokenizer

from corpus import CALIBRATION, DOCS, EXTENDED

for folder in sorted(Path(os.environ["RECALL_TEST_MODELS"]).glob("*/*/manifest.json")):
    manifest = json.loads(folder.read_text())
    folder = folder.parent
    qwen = manifest["adapter"] == "qwen3-embedding-0.6b"
    tokenizer = Tokenizer.from_file(str(folder / "tokenizer.json"))
    options = ort.SessionOptions()
    options.intra_op_num_threads = 4
    session = ort.InferenceSession(str(folder / "model.onnx"), options)

    def embed(strings):
        ids = [tokenizer.encode(s).ids for s in strings]
        matrix = np.full((len(ids), max(map(len, ids))), 151643 if qwen else 1, dtype=np.int64)
        mask = np.zeros_like(matrix)
        for i, row in enumerate(ids):
            matrix[i, :len(row)] = row
            mask[i, :len(row)] = 1
        inputs = dict(input_ids=matrix, attention_mask=mask)
        if qwen:
            inputs["position_ids"] = np.tile(np.arange(matrix.shape[1], dtype=np.int64), (len(ids), 1))
            for name in manifest["inputs"][3:]:
                inputs[name] = np.empty((len(ids), 8, 0, 128), dtype=np.float32)
        elif "token_type_ids" in manifest["inputs"]:
            inputs["token_type_ids"] = np.zeros_like(matrix)
        output = session.run([manifest["output"]], inputs)[0]
        vectors = output[np.arange(len(ids)), mask.sum(axis=1)-1] if qwen else (output * mask[:, :, None]).sum(axis=1)
        return vectors / np.linalg.norm(vectors, axis=1)[:, None]

    names = sorted(DOCS)
    batch = 1 if qwen else 8
    passages = np.vstack([embed([manifest["passagePrefix"] + DOCS[k] for k in names[i:i+batch]]) for i in range(0, len(names), batch)])
    print(folder)
    positives, negatives = [], []
    for text, target in CALIBRATION + EXTENDED:
        scores = passages @ embed([manifest["queryPrefix"] + text])[0]
        expected = scores[names.index(target)] if target else 0
        if target:
            rank = 1 + sum(scores > expected)
            positives.append(expected if rank <= 10 else 0)
        else:
            negatives.append(scores.max())
        print(f"{expected:.4f} {scores.max():.4f} {names[scores.argmax()]:15} {text}")

    print("cutoff   recall@10   unrelated empty   balanced accuracy")
    for k in (range(150, 601, 10) if qwen else range(760, 841, 5)):
        recall = np.mean(np.array(positives) >= k/1000)
        empty = np.mean(np.array(negatives) < k/1000)
        print(f"{k/1000:.3f} {recall:11.3f} {empty:17.3f} {(recall+empty)/2:19.3f}")

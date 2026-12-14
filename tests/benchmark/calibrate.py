"""Compare reference exports. Requires Python numpy, tokenizers and onnxruntime."""
import os
from pathlib import Path

os.environ["ORT_DISABLE_TELEMETRY"] = "1"

import numpy as np
import onnxruntime as ort
from tokenizers import Tokenizer

from corpus import CALIBRATION, DOCS, EXTENDED

for revision in ["int8-v1", "fp32-v1"]:
    folder = Path(os.environ["RECALL_TEST_MODELS"]) / "multilingual-e5-small" / revision
    tokenizer = Tokenizer.from_file(str(folder / "tokenizer.json"))
    options = ort.SessionOptions()
    options.intra_op_num_threads = 4
    session = ort.InferenceSession(str(folder / "model.onnx"), options)

    def embed(strings):
        ids = [tokenizer.encode(s).ids for s in strings]
        matrix = np.ones((len(ids), max(map(len, ids))), dtype=np.int64)
        mask = np.zeros_like(matrix)
        for i, row in enumerate(ids):
            matrix[i, :len(row)] = row
            mask[i, :len(row)] = 1
        output = session.run(None, dict(input_ids=matrix, attention_mask=mask, token_type_ids=np.zeros_like(matrix)))[0]
        vectors = (output * mask[:, :, None]).sum(axis=1)
        return vectors / np.linalg.norm(vectors, axis=1)[:, None]

    names = sorted(DOCS)
    passages = np.vstack([embed(["passage: " + DOCS[k] for k in names[i:i+8]]) for i in range(0, len(names), 8)])
    print(revision)
    positives, negatives = [], []
    for text, target in CALIBRATION + EXTENDED:
        scores = passages @ embed(["query: " + text])[0]
        expected = scores[names.index(target)] if target else 0
        if target:
            rank = 1 + sum(scores > expected)
            positives.append(expected if rank <= 10 else 0)
        else:
            negatives.append(scores.max())
        print(f"{expected:.4f} {scores.max():.4f} {names[scores.argmax()]:15} {text}")

    print("cutoff   recall@10   unrelated empty   balanced accuracy")
    for k in range(760, 841, 5):
        recall = np.mean(np.array(positives) >= k/1000)
        empty = np.mean(np.array(negatives) < k/1000)
        print(f"{k/1000:.3f} {recall:11.3f} {empty:17.3f} {(recall+empty)/2:19.3f}")

FROM python:3.11-slim

ENV HF_HOME=/opt/embedding-model PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1
WORKDIR /app
RUN pip install --no-cache-dir numpy==2.4.6 onnxruntime==1.32.0 tokenizers==0.23.3 huggingface_hub==2.6.0 psutil==7.2.2
COPY scripts/run-manga-embedding-job.py scripts/benchmark-manga-embeddings.py /app/
RUN python -c "from huggingface_hub import hf_hub_download; [hf_hub_download('sentence-transformers/paraphrase-multilingual-MiniLM-L12-v2', f, revision='e8f8c211226b894fcb81acc59f3b34ba3efd5f42', token=False) for f in ('tokenizer.json','onnx/model_quint8_avx2.onnx')]" \
    && chmod -R a+rX /opt/embedding-model
ENV HF_HUB_OFFLINE=1
USER 65534:65534
ENTRYPOINT ["python", "/app/run-manga-embedding-job.py"]

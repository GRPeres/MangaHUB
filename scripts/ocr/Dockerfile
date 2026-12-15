FROM python:3.11-slim
ENV PYTHONDONTWRITEBYTECODE=1 OPENBLAS_NUM_THREADS=1 OMP_NUM_THREADS=1
WORKDIR /ocr
RUN pip install --no-cache-dir onnxruntime==1.22.1 opencv-python-headless==4.12.0.88 numpy==2.2.6 PyYAML==6.0.3 Pillow==11.3.0
COPY scripts/ocr/models.py .
RUN python models.py
COPY scripts/ocr/engine.py scripts/ocr/server.py ./
USER 65534:65534
CMD ["python", "server.py"]

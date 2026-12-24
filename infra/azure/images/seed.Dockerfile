# Context staged by tools/azure/install.py: seed_secrets.py only.
ARG PYTHON_IMAGE=python:3.13-slim

FROM ${PYTHON_IMAGE}
RUN pip install --no-cache-dir cryptography==46.0.5
COPY seed_secrets.py /seed_secrets.py
USER 65534
ENV PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1
ENTRYPOINT ["python", "/seed_secrets.py"]

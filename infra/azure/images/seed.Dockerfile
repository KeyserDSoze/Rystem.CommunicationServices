# Context staged by tools/azure/install.py: the three scripts.
# Runs the seed job and, as init container of every workload with secrets, reads them from Key Vault.
ARG PYTHON_IMAGE=python:3.13-slim

FROM ${PYTHON_IMAGE}
RUN pip install --no-cache-dir cryptography==46.0.5
COPY seed_secrets.py pod_secrets.py workload_identity.py /
USER 65534
ENV PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1
ENTRYPOINT ["python", "/seed_secrets.py"]

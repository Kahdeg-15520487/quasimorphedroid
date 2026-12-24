# Single self-contained image for Quasimorph OBB data-pack creation.
# Contains converter code, Python dependencies and static toolchain support only.
# No Quasimorph game data, saves, or signing keys are baked into the image.
FROM python:3.12-slim-trixie

ENV DEBIAN_FRONTEND=noninteractive \
    PYTHONDONTWRITEBYTECODE=1 \
    PIP_DISABLE_PIP_VERSION_CHECK=1

RUN apt-get update \
 && apt-get install -y --no-install-recommends bash zip libgomp1 libicu76 \
 && rm -rf /var/lib/apt/lists/*

# Pinned converter environment (same versions as the PC-side tools bundle).
RUN python -m pip install --no-cache-dir \
      UnityPy==1.25.4 \
      lz4==4.4.5 \
      astc_encoder_py==0.1.12 \
      pillow==12.3.0 \
      texture2ddecoder==1.0.6

# Tools bundle + static converter support + Linux self-contained patcher.
COPY app /opt/qsm
COPY qsm-datapack /usr/local/bin/qsm-datapack

RUN chmod +x /usr/local/bin/qsm-datapack \
             /opt/qsm/port/*.sh \
             /opt/qsm/build/hlslcc/pmhlslcc \
             /opt/qsm/port/patch/bin/patch-selfcontained 2>/dev/null || true

ENTRYPOINT ["/usr/local/bin/qsm-datapack"]

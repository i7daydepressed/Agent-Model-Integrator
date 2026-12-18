FROM ghcr.io/berriai/litellm:v1.111.0@sha256:ce00096d012719d58c52cecfa373f7c6256dd1b0ff08f6fa607e10e9628f1f46
USER root
WORKDIR /opt/gigabridge
COPY gigabridge.py response_usage.py smoke.py litellm.yaml ./
COPY upstream_audit/sitecustomize.py upstream_audit/stream_shape.py ./upstream_audit/
COPY container_runtime.py ./gigabridge
# A ZIP extracted with umask 077 produces owner-only source files on the host.
RUN chmod 0555 gigabridge upstream_audit \
    && chmod 0444 ./*.py litellm.yaml upstream_audit/*.py \
    && install -d -m 0700 -o 65532 -g 65532 /var/lib/gigabridge
ENV PATH="/opt/gigabridge:${PATH}" PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1
USER 65532:65532
ENTRYPOINT ["/opt/gigabridge/gigabridge"]
CMD ["serve"]

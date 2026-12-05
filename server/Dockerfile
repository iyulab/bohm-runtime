# The runtime as an organization's server, in one container. Built from a published runtime
# (see build-image.sh), so the image holds no source and no SDK.
FROM mcr.microsoft.com/dotnet/runtime-deps:10.0
COPY publish/ /app/
COPY entrypoint.sh /app/entrypoint.sh
# Owned by the account the runtime runs as, so a named volume made from it can be written.
RUN mkdir -p /data && chown app:app /data
# Applications and their data live in /data: mount a folder of the server there so they outlive the container.
VOLUME /data
# 8443: the company network listener. The runtime's loopback port (8080) stays inside the container.
EXPOSE 8443
USER app
ENTRYPOINT ["/bin/sh", "/app/entrypoint.sh"]

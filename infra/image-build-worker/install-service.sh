#!/usr/bin/env bash
set -euo pipefail

# Run on the dedicated Azure Linux VM after installing Docker and Buildx.
# This script and azure-identity.py must be in the same directory.
if [ "$#" != 8 ]; then
  printf '%s\n' 'Usage: install-service.sh IP REGISTRY TENANT SECRET_URL WORKER_IMAGE FOUNDATION_IMAGE BUILDER_IMAGE WORKSPACE_ID' >&2
  exit 2
fi
worker_ip=$1
registry=$2
tenant=$3
secret_url=$4
worker_image=$5
foundation_image=$6
builder_image=$7
workspace_id=$8

[[ "$worker_ip" =~ ^[0-9.]+$ && "$registry" =~ ^[a-z0-9]+\.azurecr\.io$ &&
   "$tenant" =~ ^[a-f0-9-]{36}$ && "$workspace_id" =~ ^[a-f0-9-]{36}$ &&
   "$secret_url" =~ ^https://[a-z0-9-]+\.vault\.azure\.net/secrets/[a-z0-9-]+$ ]] || exit 2
for image in "$worker_image" "$foundation_image" "$builder_image"; do
  [[ "$image" =~ ^"$registry"/[a-z0-9/-]+@sha256:[a-f0-9]{64}$ ]] || exit 2
done

umask 077
install -d -m 0700 /etc/elsa-image-worker /etc/elsa-image-worker/docker /var/lib/elsa-image-worker
install -m 0755 "$(dirname "$0")/azure-identity.py" /usr/local/sbin/elsa-image-worker-identity
cd /etc/elsa-image-worker
if [ ! -s worker.pem ] || [ ! -s worker.key ]; then
  openssl req -x509 -newkey rsa:3072 -sha256 -nodes -days 365 -keyout worker.key -out worker.pem \
    -subj "/CN=$worker_ip" -addext "subjectAltName=IP:$worker_ip,IP:127.0.0.1" 2>/dev/null
fi

cat > profile.env <<EOF
ImageBuildPilot__Workspaces__0=$workspace_id
ImageBuildPilot__FoundationImage=$foundation_image
ImageBuildPilot__BuilderImage=$builder_image
ImageBuildPilot__RegistryPrefix=$registry/pilot
Kestrel__Certificates__Default__Path=/worker-config/worker.pem
Kestrel__Certificates__Default__KeyPath=/worker-config/worker.key
DOCKER_CONFIG=/worker-docker-config
BUILDX_CONFIG=/tmp/elsa-buildx
EOF

cat > /etc/systemd/system/elsa-image-worker-registry.service <<EOF
[Unit]
Description=Refresh Elsa image worker registry login
After=docker.service network-online.target
Requires=docker.service
[Service]
Type=oneshot
ExecStart=/usr/local/sbin/elsa-image-worker-identity registry $registry $tenant /etc/elsa-image-worker/docker
EOF

cat > /etc/systemd/system/elsa-image-worker-registry.timer <<'EOF'
[Unit]
Description=Keep the Elsa image worker registry login current
[Timer]
OnBootSec=2min
OnUnitActiveSec=45min
[Install]
WantedBy=timers.target
EOF

cat > /etc/systemd/system/elsa-image-worker.service <<EOF
[Unit]
Description=Elsa Control dedicated Docker image worker
After=docker.service network-online.target elsa-image-worker-registry.service
Requires=docker.service elsa-image-worker-registry.service
Wants=network-online.target
[Service]
Restart=always
RestartSec=15
ExecStartPre=/usr/local/sbin/elsa-image-worker-identity key $secret_url /etc/elsa-image-worker/access.env
ExecStartPre=/usr/bin/docker --config /etc/elsa-image-worker/docker pull $worker_image
ExecStart=/usr/bin/docker run --rm --init --name elsa-image-worker --publish 8443:8443 \
  --mount type=bind,src=/var/run/docker.sock,dst=/var/run/docker.sock \
  --mount type=bind,src=/etc/elsa-image-worker/worker.pem,dst=/worker-config/worker.pem,readonly \
  --mount type=bind,src=/etc/elsa-image-worker/worker.key,dst=/worker-config/worker.key,readonly \
  --mount type=bind,src=/etc/elsa-image-worker/docker,dst=/worker-docker-config,readonly \
  --mount type=bind,src=/var/lib/elsa-image-worker,dst=/var/lib/elsa-image-worker \
  --env-file /etc/elsa-image-worker/profile.env --env-file /etc/elsa-image-worker/access.env $worker_image
[Install]
WantedBy=multi-user.target
EOF

systemctl daemon-reload
systemctl enable --now elsa-image-worker-registry.timer
systemctl enable elsa-image-worker.service
systemctl restart elsa-image-worker.service
openssl x509 -in worker.pem -noout -fingerprint -sha256 | cut -d= -f2 | tr -d :

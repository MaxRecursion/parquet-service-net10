#!/usr/bin/env bash
set -euo pipefail

# Reuse Compose's digest-only images on slow links. A missing cache entry
# (or an incompatible Docker archive) falls back to kubelet pulling the pin.
load_cached_image() {
  local ref repo
  ref=$(awk '/image:/ {print $2}' "$1" | sed -E 's/:[^/]+@/@/')
  docker image inspect "$ref" >/dev/null 2>&1 || return 0
  repo=${ref%@*}
  [[ $repo == */* ]] || repo=library/$repo
  docker save "$ref" | docker exec -i parquet-net10-control-plane ctr -n k8s.io images import \
    --local --platform "linux/$arch" --digests --base-name "docker.io/$repo" --no-unpack - \
    || echo "Could not preload $repo, falling back to kubelet" >&2
}

if command -v sha256sum >/dev/null; then SHA="sha256sum"; else SHA="shasum -a 256"; fi
tmp=$(mktemp -d .tools/tmp/parquet-net10-cluster.XXXXXX)
trap 'find "$tmp" -depth -delete' EXIT

fetch() { # url sha256 dest
  curl -fsSL --retry 8 --retry-all-errors --max-time 1800 --connect-timeout 60 -o "$3" "$1"
  echo "$2  $3" | $SHA -c - >/dev/null || { echo "checksum mismatch for $1" >&2; exit 1; }
}

kind create cluster --name parquet-net10 --config deploy/local/kind.yaml --wait 5m
fetch https://github.com/kubernetes-sigs/gateway-api/releases/download/v1.7.0/standard-install.yaml \
  4e2602c4cbe1afbc394d86f4ac6522e1a5263b01133bba1e40a6d1a549e753a1 "$tmp/gateway.yaml"
kubectl apply --server-side -f "$tmp/gateway.yaml"
fetch https://traefik.github.io/charts/traefik/traefik-43.3.1.tgz \
  dab046af32b64911ab9be7f5406aefef7547f6a47b226362967c56577a9d4142 "$tmp/traefik.tgz"
fetch https://kedacore.github.io/charts/keda-2.21.2.tgz \
  29e054e2e65804f60c2dc988c0f0f3963217f36785051d558ef7933b806cb622 "$tmp/keda.tgz"
helm install traefik "$tmp/traefik.tgz" -n traefik --create-namespace -f deploy/local/traefik.yaml --wait --timeout 15m
helm install keda "$tmp/keda.tgz" -n keda --create-namespace --set-string image.keda.tag=2.21.2@sha256:23a924c8e5af169e337d6dd2615428b568e7512aeafb09cf292805ddd623a9f0 --wait --timeout 15m

kubectl create namespace backing
kubectl create namespace parquet
kubectl -n backing create configmap rabbitmq --from-file=deploy/compose/rabbitmq.conf
kubectl -n backing create configmap otel-lgtm --from-file=deploy/compose/custom.yaml \
  --from-file=deploy/compose/alerts.yaml --from-file=deploy/compose/dashboards
kubectl -n backing apply -f deploy/local/secrets.yaml
arch=$(kubectl get node parquet-net10-control-plane -o jsonpath='{.status.nodeInfo.architecture}')
for service in postgres rabbitmq seaweedfs otel-lgtm; do
  load_cached_image "deploy/local/$service.yaml"
  kubectl -n backing apply -f "deploy/local/$service.yaml"
done
kubectl -n backing wait --for=condition=Available deployment --all --timeout=20m
kubectl -n parquet apply -f deploy/local/app-secret.yaml
make build
kind load docker-image parquet-net10:local --name parquet-net10
chart=deploy/helm/parquet-service
helm install parquet "$chart" -n parquet -f "$chart/values-local.yaml" --wait --timeout 10m

#!/usr/bin/env bash
# Three simulated hospitals + the hub on one machine, without Docker or a broker:
# the gateways reach the hub over HTTPS-style forwarding (HubForwarding), exactly like a firewalled site.
#
#   ./deploy/enterprise/run-local.sh            then open http://localhost:5090 (hub), :5080 :5081 :5082 (units)
#
# Ctrl+C stops everything.
set -euo pipefail
cd "$(dirname "$0")/../.."
out="${TMPDIR:-/tmp}/openbedside-local"
dotnet publish src/OpenBedside.Gateway -c Release -o "$out/gateway" >/dev/null
dotnet publish src/OpenBedside.Hub -c Release -o "$out/hub" >/dev/null

pids=()
trap 'kill "${pids[@]}" 2>/dev/null' EXIT

(cd "$out/hub" && exec dotnet OpenBedside.Hub.dll --urls http://localhost:5090 \
  --Hub:IngestApiKeys:northfield=local-k1 --Hub:IngestApiKeys:riverside=local-k2 --Hub:IngestApiKeys:lakeside=local-k3) & pids+=($!)

gateway() { # name display key http beds seed portOffset
  local o=$7
  (cd "$out/gateway" && exec dotnet OpenBedside.Gateway.dll --urls "http://localhost:$4" \
    --Gateway:EmbeddedSimulatorBeds="$5" --Gateway:SimulatorSeed="$6" --Gateway:ScenarioCycleSeconds=180 \
    --Gateway:BspPort=$((5600 + o)) --Gateway:VentilatorPort=$((5601 + o)) --Gateway:AdtPort=$((2575 + o)) \
    --Gateway:SimulatorPumpBasePort=$((5700 + o * 10)) --Gateway:EmbeddedEmrPort=$((6661 + o)) --Gateway:OutboundQueuePath= \
    --Messaging:Site="$1" --Messaging:SiteDisplayName="$2" \
    --HubForwarding:Url=http://localhost:5090 --HubForwarding:ApiKey="$3") & pids+=($!)
}
gateway northfield "Northfield General · ICU 1"          local-k1 5080 8  1 0
gateway riverside  "Riverside University · Cardiac ICU"  local-k2 5081 6  2 10
gateway lakeside   "Lakeside Community · ICU"            local-k3 5082 10 3 20

echo "Hub: http://localhost:5090   Units: http://localhost:5080  :5081  :5082   (Ctrl+C to stop)"
wait

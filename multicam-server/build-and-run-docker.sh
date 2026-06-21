#!/usr/bin/env bash
IMAGE_NAME=${1:-multicam-server:local}
HTTP_PORT=${2:-8080}
UDP_PORT=${3:-54321}

echo "Building $IMAGE_NAME..."
docker build -t "$IMAGE_NAME" . || { echo "docker build failed"; exit 1; }

echo "Running container (HTTP:$HTTP_PORT, UDP:$UDP_PORT)..."
docker run --rm -p "$HTTP_PORT":8080 -p "$UDP_PORT":"$UDP_PORT"/udp --name multicam-server "$IMAGE_NAME"

#!/bin/bash
# ============================================================================
# Build and Push Container Images to ECR
# ============================================================================
# Usage: bash scripts/build-push.sh [dev|prod] [api|web|all] [tag]
# ============================================================================

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
INFRA_DIR="$(dirname "$SCRIPT_DIR")"
PROJECT_ROOT="$(dirname "$INFRA_DIR")"

# Colors
RED='\033[0;31m'
GREEN='\033[0;32m'
YELLOW='\033[1;33m'
NC='\033[0m'

ENV="${1:-dev}"
# Same rule as awsName in lib/sekiban-dynamodb-stack.ts
aws_name() { printf '%s' "$1" | sed 's/[^A-Za-z0-9-]/-/g'; }
PREFIX="$(aws_name sekibandcborleansaws)"
SERVICE="${2:-all}"
TAG="${3:-$(date -u +%Y%m%d%H%M%S)}"

echo "Environment: ${ENV}"
echo "Service: ${SERVICE}"
echo "Tag: ${TAG}"
echo ""

# Get configuration
REGION=$(jq -r '.region' "$INFRA_DIR/config/${ENV}.json")
ACCOUNT=$(aws sts get-caller-identity --query 'Account' --output text)
ECR_URI="${ACCOUNT}.dkr.ecr.${REGION}.amazonaws.com"

echo -e "${YELLOW}Logging in to ECR...${NC}"
aws ecr get-login-password --region "$REGION" | docker login --username AWS --password-stdin "$ECR_URI"

build_and_push() {
    local service_name=$1
    local dockerfile=$2
    local repo_name=$3

    echo -e "${YELLOW}Building ${service_name} container image...${NC}"
    docker buildx build \
        --platform linux/arm64 \
        --tag "${ECR_URI}/${repo_name}:${TAG}" \
        --push \
        -f "$dockerfile" \
        "$PROJECT_ROOT"

    echo -e "${GREEN}Image pushed: ${ECR_URI}/${repo_name}:${TAG}${NC}"
}

if [[ "$SERVICE" = "api" || "$SERVICE" = "all" ]]; then
    build_and_push "API" \
        "$PROJECT_ROOT/SekibanDcbOrleansAws.ApiService/Dockerfile" \
        "${PREFIX}-api-${ENV}"
fi

if [[ "$SERVICE" = "web" || "$SERVICE" = "all" ]]; then
#if (react)
    # The Dockerfile runs `npm ci`, which needs the lock file.
    if [[ ! -f "$PROJECT_ROOT/SekibanDcbOrleansAws.WebNext/package-lock.json" ]]; then
        (cd "$PROJECT_ROOT/SekibanDcbOrleansAws.WebNext" && npm install --package-lock-only --ignore-scripts)
    fi
#endif
    build_and_push "Web" \
#if (react)
        "$PROJECT_ROOT/SekibanDcbOrleansAws.WebNext/Dockerfile" \
#endif
#if (blazor)
        "$PROJECT_ROOT/SekibanDcbOrleansAws.Web/Dockerfile" \
#endif
        "${PREFIX}-web-${ENV}"
fi

echo -e "${GREEN}Done!${NC}"
if [[ "$SERVICE" = "all" ]]; then
    echo "To run these images: npx cdk deploy -c env=${ENV} -c imageTag=${TAG}"
fi

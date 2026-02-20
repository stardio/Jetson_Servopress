#!/usr/bin/env bash
set -euo pipefail

# Jetson Ubuntu에서 SOEM shared library 설치 스크립트
# 실행: sudo ./setup_soem_jetson.sh [SOEM_SOURCE_DIR]
# 예시: sudo ./setup_soem_jetson.sh /home/jetson/ls_ethercat_backend/SOEM-master

if [[ $EUID -ne 0 ]]; then
  echo "sudo로 실행하세요."
  exit 1
fi

WORKDIR="/opt/soem-build"
SRC_DIR="$WORKDIR/SOEM-master"
INPUT_SRC_DIR="${1:-}"
SOEM_TAG="${SOEM_TAG:-v1.4.0}"

apt update
apt install -y build-essential cmake git

mkdir -p "$WORKDIR"
if [[ -n "$INPUT_SRC_DIR" && -d "$INPUT_SRC_DIR" ]]; then
  SRC_DIR="$INPUT_SRC_DIR"
  echo "로컬 SOEM 소스 사용: $SRC_DIR"
elif [[ ! -d "$SRC_DIR" ]]; then
  echo "SOEM 소스 다운로드 (tag: $SOEM_TAG)"
  git clone --branch "$SOEM_TAG" --depth 1 https://github.com/OpenEtherCATsociety/SOEM.git "$SRC_DIR"
elif [[ -d "$SRC_DIR/.git" ]]; then
  echo "SOEM 소스 업데이트 (tag: $SOEM_TAG)"
  git -C "$SRC_DIR" fetch --tags --depth 1 origin "$SOEM_TAG" || true
  git -C "$SRC_DIR" checkout "$SOEM_TAG"
fi

cd "$SRC_DIR"
mkdir -p build
cd build
cmake -DBUILD_SHARED_LIBS=ON -DCMAKE_BUILD_TYPE=Release ..
cmake --build . -- -j"$(nproc)"
cmake --install .

ldconfig

need_wrapper_build=false
if ! ldconfig -p | grep -q "libsoem.so"; then
  need_wrapper_build=true
elif ! nm -D /usr/local/lib/libsoem.so 2>/dev/null | grep -q " ec_slave_set_state$"; then
  need_wrapper_build=true
fi

if [[ "$need_wrapper_build" == true ]]; then
  echo "libsoem.so 호환 심볼 미발견 - 수동 shared 빌드 시도"
  if [[ -d "${SRC_DIR}/soem" ]]; then
    WRAPPER_C="/tmp/soem_compat_wrapper.c"
    cat > "$WRAPPER_C" <<'EOF'
#include "ethercat.h"

int ec_slave_state(unsigned short slave)
{
  return ec_slave[slave].state;
}

void ec_slave_set_state(unsigned short slave, unsigned short state)
{
  ec_slave[slave].state = state;
}
EOF

    gcc -fPIC -shared \
      "${SRC_DIR}/soem/ethercatbase.c" \
      "${SRC_DIR}/soem/ethercatcoe.c" \
      "${SRC_DIR}/soem/ethercatconfig.c" \
      "${SRC_DIR}/soem/ethercatdc.c" \
      "${SRC_DIR}/soem/ethercateoe.c" \
      "${SRC_DIR}/soem/ethercatfoe.c" \
      "${SRC_DIR}/soem/ethercatmain.c" \
      "${SRC_DIR}/soem/ethercatprint.c" \
      "${SRC_DIR}/soem/ethercatsoe.c" \
      "${SRC_DIR}/osal/linux/osal.c" \
      "${SRC_DIR}/oshw/linux/nicdrv.c" \
      "${SRC_DIR}/oshw/linux/oshw.c" \
      "$WRAPPER_C" \
      -I"${SRC_DIR}" -I"${SRC_DIR}/soem" -I"${SRC_DIR}/osal" -I"${SRC_DIR}/osal/linux" -I"${SRC_DIR}/oshw/linux" \
      -lpthread -lrt \
      -o /usr/local/lib/libsoem.so
    ldconfig
    rm -f "$WRAPPER_C"
  fi
fi

echo "설치 완료: libsoem.so"
ldconfig -p | grep soem || true

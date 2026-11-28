# vexel-ps: PlayStation Remote Play helper for Vexel, built on chiaki-ng's core library.
# SPDX-License-Identifier: AGPL-3.0-only WITH OpenSSL exception (see LICENSE)
#
# This builds chiaki-ng's lib/ sources directly (not chiaki-ng's own CMake project), so none of its GUI, curl,
# json-c, miniupnpc, FFmpeg or Opus dependencies are needed. Remote Play over the internet (PSN hole punching) is
# left out: src/holepunch_stub.c stands in for chiaki-ng's lib/src/remote/holepunch.c and reports it unavailable.
#
#   cmake -S helpers/vexel-ps -B build -DCHIAKI_DIR=/path/to/chiaki-ng -DPROTOC=... -DPYTHON=...
# scripts/build-ps-helper.sh fetches chiaki-ng at the pinned commit (CHIAKI_COMMIT) and does all of this.

cmake_minimum_required(VERSION 3.16)
project(vexel-ps C)

set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)

set(CHIAKI_DIR "" CACHE PATH "chiaki-ng source checkout (at the commit in CHIAKI_COMMIT)")
set(PROTOC "protoc" CACHE FILEPATH "protoc, for chiaki-ng's takion.proto")
set(PYTHON "python3" CACHE FILEPATH "Python 3 with the protobuf package, for nanopb's generator")
set(VEXEL_PS_VERSION "0.2.0" CACHE STRING "Helper version")
option(VEXEL_PS_STATIC "Link statically where possible (one self-contained binary)" ON)

if(NOT EXISTS "${CHIAKI_DIR}/lib/src/session.c")
  message(FATAL_ERROR "CHIAKI_DIR must point at a chiaki-ng checkout (scripts/build-ps-helper.sh fetches it)")
endif()
file(READ "${CMAKE_CURRENT_SOURCE_DIR}/CHIAKI_COMMIT" CHIAKI_COMMIT)
string(STRIP "${CHIAKI_COMMIT}" CHIAKI_COMMIT)

set(TP "${CHIAKI_DIR}/third-party")

# ---- nanopb + chiaki-ng's protobuf messages ----------------------------------------------------------------
set(PB_OUT "${CMAKE_CURRENT_BINARY_DIR}/pb")
file(MAKE_DIRECTORY "${PB_OUT}")
add_custom_command(
  OUTPUT "${PB_OUT}/takion.pb.c" "${PB_OUT}/takion.pb.h"
  COMMAND "${PROTOC}" "-o${PB_OUT}/takion.pb" "-I${CHIAKI_DIR}/lib/protobuf" "${CHIAKI_DIR}/lib/protobuf/takion.proto"
  COMMAND "${PYTHON}" "${TP}/nanopb/generator/nanopb_generator.py" -D "${PB_OUT}" "${PB_OUT}/takion.pb"
  DEPENDS "${CHIAKI_DIR}/lib/protobuf/takion.proto"
  WORKING_DIRECTORY "${PB_OUT}"
  COMMENT "Generating takion.pb.c with nanopb")

add_library(vexel_nanopb STATIC "${TP}/nanopb/pb_common.c" "${TP}/nanopb/pb_encode.c" "${TP}/nanopb/pb_decode.c")
target_include_directories(vexel_nanopb PUBLIC "${TP}/nanopb")
target_compile_definitions(vexel_nanopb PUBLIC PB_C99_STATIC_ASSERT)

# ---- gf-complete + jerasure (FEC) --------------------------------------------------------------------------
add_library(vexel_gf STATIC
  ${TP}/gf-complete/src/gf.c ${TP}/gf-complete/src/gf_wgen.c ${TP}/gf-complete/src/gf_w4.c ${TP}/gf-complete/src/gf_w8.c
  ${TP}/gf-complete/src/gf_w16.c ${TP}/gf-complete/src/gf_w32.c ${TP}/gf-complete/src/gf_w64.c ${TP}/gf-complete/src/gf_w128.c
  ${TP}/gf-complete/src/gf_rand.c ${TP}/gf-complete/src/gf_general.c ${TP}/gf-complete/src/gf_cpu.c)
target_include_directories(vexel_gf PUBLIC "${TP}/gf-complete/include")
if(CMAKE_C_COMPILER_ID MATCHES "Clang|GNU")
  target_compile_options(vexel_gf PRIVATE -w)
endif()

add_library(vexel_jerasure STATIC
  ${TP}/jerasure/src/galois.c ${TP}/jerasure/src/jerasure.c ${TP}/jerasure/src/reed_sol.c
  ${TP}/jerasure/src/cauchy.c ${TP}/jerasure/src/liberation.c)
target_include_directories(vexel_jerasure PUBLIC "${TP}/jerasure/include")
target_link_libraries(vexel_jerasure PUBLIC vexel_gf)
if(CMAKE_C_COMPILER_ID MATCHES "Clang|GNU")
  target_compile_options(vexel_jerasure PRIVATE -w)
endif()

# ---- chiaki-ng's core library (no Opus, no FFmpeg, no PSN hole punching) ------------------------------------
set(CL "${CHIAKI_DIR}/lib/src")
set(CHIAKI_LIB_ENABLE_OPUS 0)
set(CHIAKI_LIB_ENABLE_PI_DECODER 0)
configure_file("${CHIAKI_DIR}/lib/config.h.in" "${CMAKE_CURRENT_BINARY_DIR}/chiaki-config/chiaki/config.h")

add_library(vexel_chiaki STATIC
  ${CL}/common.c ${CL}/sock.c ${CL}/session.c ${CL}/thread.c ${CL}/base64.c ${CL}/http.c ${CL}/log.c ${CL}/ctrl.c
  ${CL}/rpcrypt.c ${CL}/takion.c ${CL}/senkusha.c ${CL}/streamconnection.c ${CL}/ecdh.c ${CL}/launchspec.c
  ${CL}/random.c ${CL}/gkcrypt.c ${CL}/audio.c ${CL}/audioreceiver.c ${CL}/audiosender.c ${CL}/videoreceiver.c
  ${CL}/frameprocessor.c ${CL}/packetstats.c ${CL}/discovery.c ${CL}/congestioncontrol.c ${CL}/stoppipe.c
  ${CL}/reorderqueue.c ${CL}/discoveryservice.c ${CL}/feedback.c ${CL}/feedbacksender.c ${CL}/controller.c
  ${CL}/takionsendbuffer.c ${CL}/time.c ${CL}/fec.c ${CL}/regist.c ${CL}/orientation.c ${CL}/bitstream.c
  ${CL}/remote/rudp.c ${CL}/remote/rudpsendbuffer.c
  src/holepunch_stub.c
  "${PB_OUT}/takion.pb.c")
# config.h first, so chiaki-ng's own (unconfigured) include dir doesn't shadow it.
target_include_directories(vexel_chiaki BEFORE PUBLIC "${CMAKE_CURRENT_BINARY_DIR}/chiaki-config")
target_include_directories(vexel_chiaki PUBLIC "${CHIAKI_DIR}/lib/include" "${PB_OUT}")
target_compile_definitions(vexel_chiaki PUBLIC
  CHIAKI_VERSION_MAJOR=1 CHIAKI_VERSION_MINOR=9 CHIAKI_VERSION_PATCH=9 CHIAKI_VERSION="1.9.9")
target_link_libraries(vexel_chiaki PUBLIC vexel_nanopb vexel_jerasure)
if(CMAKE_C_COMPILER_ID MATCHES "Clang|GNU")
  target_compile_options(vexel_chiaki PRIVATE -Wno-unused-function -Wno-deprecated-declarations)
endif()

find_package(Threads REQUIRED)
target_link_libraries(vexel_chiaki PUBLIC Threads::Threads)

if(VEXEL_PS_STATIC)
  set(OPENSSL_USE_STATIC_LIBS TRUE)
endif()
find_package(OpenSSL REQUIRED COMPONENTS Crypto)
target_link_libraries(vexel_chiaki PUBLIC OpenSSL::Crypto)

if(WIN32)
  target_link_libraries(vexel_chiaki PUBLIC ws2_32 wsock32 bcrypt iphlpapi crypt32)
elseif(APPLE)
  target_link_libraries(vexel_chiaki PUBLIC "-framework CoreServices")
else()
  target_link_libraries(vexel_chiaki PUBLIC ${CMAKE_DL_LIBS} m)
endif()

# ---- the helper --------------------------------------------------------------------------------------------
add_executable(vexel-ps src/main.c src/frame.c src/fake.c src/stream.c src/json.c)
target_include_directories(vexel-ps PRIVATE src)
target_link_libraries(vexel-ps PRIVATE vexel_chiaki)
target_compile_definitions(vexel-ps PRIVATE VEXEL_PS_VERSION="${VEXEL_PS_VERSION}" VEXEL_CHIAKI_COMMIT="${CHIAKI_COMMIT}")
if(CMAKE_C_COMPILER_ID MATCHES "Clang|GNU")
  target_compile_options(vexel-ps PRIVATE -Wall -Wextra -Wno-unused-parameter)
endif()
if(WIN32 AND VEXEL_PS_STATIC)
  target_link_options(vexel-ps PRIVATE -static -static-libgcc)
elseif(UNIX AND NOT APPLE AND VEXEL_PS_STATIC)
  target_link_options(vexel-ps PRIVATE -static-libgcc)
endif()

install(TARGETS vexel-ps RUNTIME DESTINATION .)

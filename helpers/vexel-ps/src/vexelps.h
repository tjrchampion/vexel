// SPDX-License-Identifier: AGPL-3.0-only WITH OpenSSL exception (see LICENSE)
//
// vexel-ps: the pipe protocol (docs/PS-HELPER-PROTOCOL.md in the Vexel repository) and the pieces shared by the
// real (chiaki-ng) and fake modes.

#ifndef VEXEL_PS_H
#define VEXEL_PS_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#define VPS_PROTOCOL 2 // 2: motion timestamps, HAPTICS, MIC, "mic", "dualsense_intensity"

// Frame kinds (the byte after the 4-byte length).
enum
{
	VPS_KIND_CONTROL = 0x01, // JSON object, both ways
	VPS_KIND_VIDEO = 0x02,   // helper -> app: one access unit
	VPS_KIND_AUDIO = 0x03,   // helper -> app: one Opus packet
	VPS_KIND_HAPTICS = 0x04, // helper -> app: one haptics packet (3 kHz stereo s16le PCM)
	VPS_KIND_PAD = 0x10,     // app -> helper: controller state
	VPS_KIND_MIC = 0x11      // app -> helper: one microphone Opus packet
};

#define VPS_MAX_FRAME (16u * 1024u * 1024u)
#define VPS_VIDEO_HEADER 16
#define VPS_AUDIO_HEADER 12
#define VPS_HAPTICS_HEADER 12
#define VPS_MIC_HEADER 4
#define VPS_PAD_BASE 30   // without motion
#define VPS_PAD_FULL 54   // with motion
#define VPS_PAD_STAMPED 62 // with motion and its timestamp
#define VPS_MIC_PACKET 40 // what Remote Play takes: Opus, 48 kHz stereo, 10 ms, constant 32 kbps

// Video flags.
enum { VPS_VIDEO_KEYFRAME = 1, VPS_VIDEO_RECOVERED = 2, VPS_VIDEO_HEVC = 4 };

// Buttons as the protocol numbers them (the app's own order, not the console's).
enum
{
	VPS_BTN_CROSS = 1u << 0, VPS_BTN_CIRCLE = 1u << 1, VPS_BTN_SQUARE = 1u << 2, VPS_BTN_TRIANGLE = 1u << 3,
	VPS_BTN_L1 = 1u << 4, VPS_BTN_R1 = 1u << 5, VPS_BTN_L3 = 1u << 6, VPS_BTN_R3 = 1u << 7,
	VPS_BTN_OPTIONS = 1u << 8, VPS_BTN_CREATE = 1u << 9, VPS_BTN_PS = 1u << 10, VPS_BTN_TOUCHPAD = 1u << 11,
	VPS_BTN_UP = 1u << 12, VPS_BTN_DOWN = 1u << 13, VPS_BTN_LEFT = 1u << 14, VPS_BTN_RIGHT = 1u << 15
};

typedef struct
{
	bool down;
	uint16_t x, y; // 0..65535 across / down the touchpad
} VpsTouch;

typedef struct
{
	uint32_t buttons;
	int16_t lx, ly, rx, ry; // down and right positive
	uint8_t l2, r2;
	VpsTouch touch[2];
	bool has_motion;
	float gyro[3];  // rad/s
	float accel[3]; // g
	bool has_timestamp;
	uint64_t timestamp_us; // the sensor's own clock
} VpsPad;

// ---- frame.c: framing on stdin / stdout --------------------------------------------------------------------
void vps_io_init(void);
// Reads one frame. Returns the payload (malloc'd, caller frees) and sets kind and size; NULL at end of input or on
// a malformed frame (bad_frame set).
uint8_t *vps_read_frame(uint8_t *kind, uint32_t *size, bool *bad_frame);
// Writes one frame (thread safe). head may be NULL.
bool vps_write_frame(uint8_t kind, const uint8_t *head, size_t head_size, const uint8_t *body, size_t body_size);
bool vps_send_json(const char *json);
void vps_send_log(const char *level, const char *msg);
void vps_send_error(const char *op, const char *code, const char *msg);
bool vps_send_video(uint64_t ts_us, uint32_t seq, uint8_t flags, uint16_t frames_lost, const uint8_t *au, size_t size);
bool vps_send_audio(uint64_t ts_us, uint32_t seq, const uint8_t *opus, size_t size);
bool vps_send_haptics(uint64_t ts_us, uint32_t seq, const uint8_t *pcm, size_t size);
bool vps_parse_pad(const uint8_t *p, size_t size, VpsPad *out);
// A MIC frame: sequence number and the Opus packet (points into p). False when it's too short.
bool vps_parse_mic(const uint8_t *p, size_t size, uint32_t *seq, const uint8_t **opus, size_t *opus_size);
uint64_t vps_now_us(void);
// Whether an Annex-B access unit holds a keyframe (H.264 IDR or SPS; HEVC IRAP or VPS/SPS).
bool vps_is_keyframe(const uint8_t *au, size_t size, bool hevc);

// ---- json.c: just enough JSON ------------------------------------------------------------------------------
typedef struct VpsJson VpsJson;
VpsJson *vps_json_parse(const char *text, size_t len);
void vps_json_free(VpsJson *j);
const char *vps_json_str(const VpsJson *j, const char *key); // NULL if missing or not a string
double vps_json_num(const VpsJson *j, const char *key, double dflt);
bool vps_json_bool(const VpsJson *j, const char *key, bool dflt);

// A growable JSON writer: vps_jw_begin, fields, vps_jw_end -> malloc'd string.
typedef struct
{
	char *buf;
	size_t len, cap;
	bool first;
} VpsJw;
void vps_jw_begin(VpsJw *w, const char *type);
void vps_jw_str(VpsJw *w, const char *key, const char *value);
void vps_jw_num(VpsJw *w, const char *key, double value);
void vps_jw_bool(VpsJw *w, const char *key, bool value);
void vps_jw_hex(VpsJw *w, const char *key, const uint8_t *bytes, size_t n);
void vps_jw_bytes(VpsJw *w, const char *key, const uint8_t *bytes, size_t n); // a JSON array of numbers
char *vps_jw_end(VpsJw *w);
// Sends and frees.
void vps_jw_send(VpsJw *w);

bool vps_hex_decode(const char *hex, uint8_t *out, size_t out_size, size_t *written);

// ---- the two modes -----------------------------------------------------------------------------------------
// Each handles one command (a parsed control message). Returns false when the helper should exit.
typedef struct
{
	bool (*command)(const VpsJson *msg, const char *type);
	void (*pad)(const VpsPad *pad);
	void (*mic)(const uint8_t *opus, size_t size);
	void (*shutdown)(void);
} VpsMode;

const VpsMode *vps_real_mode(void);
const VpsMode *vps_fake_mode(const char *video_file);

int vps_self_test(void);

#endif

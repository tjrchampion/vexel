// SPDX-License-Identifier: AGPL-3.0-only WITH OpenSSL exception (see LICENSE)
//
// Framing on stdin / stdout: [u32 little-endian length][u8 kind][length - 1 bytes]. See PS-HELPER-PROTOCOL.md.

#include "vexelps.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#ifdef _WIN32
#include <fcntl.h>
#include <io.h>
#include <windows.h>
#else
#include <pthread.h>
#include <time.h>
#endif

#ifdef _WIN32
static CRITICAL_SECTION out_lock;
#define LOCK() EnterCriticalSection(&out_lock)
#define UNLOCK() LeaveCriticalSection(&out_lock)
#else
static pthread_mutex_t out_lock = PTHREAD_MUTEX_INITIALIZER;
#define LOCK() pthread_mutex_lock(&out_lock)
#define UNLOCK() pthread_mutex_unlock(&out_lock)
#endif

static bool out_broken;

void vps_io_init(void)
{
#ifdef _WIN32
	InitializeCriticalSection(&out_lock);
	_setmode(_fileno(stdin), _O_BINARY);
	_setmode(_fileno(stdout), _O_BINARY);
#endif
	setvbuf(stdout, NULL, _IOFBF, 1 << 16);
}

static void put_u32(uint8_t *p, uint32_t v)
{
	p[0] = (uint8_t)v; p[1] = (uint8_t)(v >> 8); p[2] = (uint8_t)(v >> 16); p[3] = (uint8_t)(v >> 24);
}

static void put_u64(uint8_t *p, uint64_t v)
{
	put_u32(p, (uint32_t)v);
	put_u32(p + 4, (uint32_t)(v >> 32));
}

static uint32_t get_u32(const uint8_t *p)
{
	return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

static uint16_t get_u16(const uint8_t *p) { return (uint16_t)(p[0] | (p[1] << 8)); }

static bool read_all(uint8_t *buf, size_t n)
{
	size_t got = 0;
	while(got < n)
	{
		size_t r = fread(buf + got, 1, n - got, stdin);
		if(r == 0)
			return false;
		got += r;
	}
	return true;
}

uint8_t *vps_read_frame(uint8_t *kind, uint32_t *size, bool *bad_frame)
{
	uint8_t head[5];
	*bad_frame = false;
	if(!read_all(head, 4))
		return NULL;
	uint32_t len = get_u32(head);
	if(len < 1 || len > VPS_MAX_FRAME)
	{
		*bad_frame = true;
		return NULL;
	}
	if(!read_all(head + 4, 1))
		return NULL;
	*kind = head[4];
	*size = len - 1;
	uint8_t *buf = malloc(len); // one spare byte: JSON gets a terminator
	if(!buf)
		return NULL;
	if(!read_all(buf, len - 1))
	{
		free(buf);
		return NULL;
	}
	buf[len - 1] = 0;
	return buf;
}

bool vps_write_frame(uint8_t kind, const uint8_t *head, size_t head_size, const uint8_t *body, size_t body_size)
{
	size_t total = 1 + head_size + body_size;
	if(total > VPS_MAX_FRAME)
		return false;
	uint8_t h[5];
	put_u32(h, (uint32_t)total);
	h[4] = kind;
	LOCK();
	bool ok = !out_broken;
	if(ok)
	{
		ok = fwrite(h, 1, 5, stdout) == 5
			&& (head_size == 0 || fwrite(head, 1, head_size, stdout) == head_size)
			&& (body_size == 0 || fwrite(body, 1, body_size, stdout) == body_size)
			&& fflush(stdout) == 0;
		if(!ok)
			out_broken = true;
	}
	UNLOCK();
	return ok;
}

bool vps_send_json(const char *json)
{
	return vps_write_frame(VPS_KIND_CONTROL, NULL, 0, (const uint8_t *)json, strlen(json));
}

void vps_send_log(const char *level, const char *msg)
{
	VpsJw w;
	vps_jw_begin(&w, "log");
	vps_jw_str(&w, "level", level);
	vps_jw_str(&w, "message", msg);
	vps_jw_send(&w);
}

void vps_send_error(const char *op, const char *code, const char *msg)
{
	VpsJw w;
	vps_jw_begin(&w, "error");
	vps_jw_str(&w, "op", op);
	vps_jw_str(&w, "code", code);
	vps_jw_str(&w, "message", msg);
	vps_jw_send(&w);
}

bool vps_send_video(uint64_t ts_us, uint32_t seq, uint8_t flags, uint16_t frames_lost, const uint8_t *au, size_t size)
{
	uint8_t h[VPS_VIDEO_HEADER];
	put_u64(h, ts_us);
	put_u32(h + 8, seq);
	h[12] = flags;
	h[13] = 0;
	h[14] = (uint8_t)frames_lost;
	h[15] = (uint8_t)(frames_lost >> 8);
	return vps_write_frame(VPS_KIND_VIDEO, h, sizeof(h), au, size);
}

bool vps_send_audio(uint64_t ts_us, uint32_t seq, const uint8_t *opus, size_t size)
{
	uint8_t h[VPS_AUDIO_HEADER];
	put_u64(h, ts_us);
	put_u32(h + 8, seq);
	return vps_write_frame(VPS_KIND_AUDIO, h, sizeof(h), opus, size);
}

bool vps_send_haptics(uint64_t ts_us, uint32_t seq, const uint8_t *pcm, size_t size)
{
	uint8_t h[VPS_HAPTICS_HEADER];
	put_u64(h, ts_us);
	put_u32(h + 8, seq);
	return vps_write_frame(VPS_KIND_HAPTICS, h, sizeof(h), pcm, size);
}

bool vps_parse_mic(const uint8_t *p, size_t size, uint32_t *seq, const uint8_t **opus, size_t *opus_size)
{
	if(size < VPS_MIC_HEADER)
		return false;
	*seq = get_u32(p);
	*opus = p + VPS_MIC_HEADER;
	*opus_size = size - VPS_MIC_HEADER;
	return true;
}

static float get_f32(const uint8_t *p)
{
	uint32_t u = get_u32(p);
	float f;
	memcpy(&f, &u, sizeof(f));
	return f;
}

bool vps_parse_pad(const uint8_t *p, size_t size, VpsPad *o)
{
	if(size < VPS_PAD_BASE)
		return false;
	memset(o, 0, sizeof(*o));
	o->buttons = get_u32(p);
	o->lx = (int16_t)get_u16(p + 4);
	o->ly = (int16_t)get_u16(p + 6);
	o->rx = (int16_t)get_u16(p + 8);
	o->ry = (int16_t)get_u16(p + 10);
	o->l2 = p[12];
	o->r2 = p[13];
	for(int i = 0; i < 2; i++)
	{
		const uint8_t *t = p + 14 + i * 6;
		o->touch[i].down = (t[0] & 1) != 0;
		o->touch[i].x = get_u16(t + 2);
		o->touch[i].y = get_u16(t + 4);
	}
	uint8_t flags = p[26];
	if((flags & 1) && size >= VPS_PAD_FULL)
	{
		o->has_motion = true;
		for(int i = 0; i < 3; i++)
		{
			o->gyro[i] = get_f32(p + 30 + i * 4);
			o->accel[i] = get_f32(p + 42 + i * 4);
		}
		if((flags & 2) && size >= VPS_PAD_STAMPED)
		{
			o->has_timestamp = true;
			o->timestamp_us = (uint64_t)get_u32(p + 54) | ((uint64_t)get_u32(p + 58) << 32);
		}
	}
	return true;
}

uint64_t vps_now_us(void)
{
#ifdef _WIN32
	static LARGE_INTEGER freq;
	LARGE_INTEGER now;
	if(!freq.QuadPart)
		QueryPerformanceFrequency(&freq);
	QueryPerformanceCounter(&now);
	return (uint64_t)((double)now.QuadPart * 1e6 / (double)freq.QuadPart);
#else
	struct timespec ts;
	clock_gettime(CLOCK_MONOTONIC, &ts);
	return (uint64_t)ts.tv_sec * 1000000u + (uint64_t)ts.tv_nsec / 1000u;
#endif
}

bool vps_is_keyframe(const uint8_t *d, size_t n, bool hevc)
{
	for(size_t i = 0; i + 3 < n; i++)
	{
		if(d[i] != 0 || d[i + 1] != 0 || d[i + 2] != 1)
			continue;
		uint8_t b = d[i + 3];
		if(hevc)
		{
			int t = (b >> 1) & 0x3F;
			if((t >= 16 && t <= 21) || t == 32 || t == 33)
				return true;
		}
		else
		{
			int t = b & 0x1F;
			if(t == 5 || t == 7)
				return true;
		}
	}
	return false;
}

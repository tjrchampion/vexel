// SPDX-License-Identifier: AGPL-3.0-only WITH OpenSSL exception (see LICENSE)
//
// --fake: a pretend console behind the same protocol, so the app can be tested end to end without a PlayStation
// (and without sending a single packet). Pairing works with PIN 12345678; a stream sends video access units (from
// --fake-video FILE, an H.264 Annex-B file, looped; or small synthetic ones), Opus silence, stats, and a rumble
// whenever Cross goes down. Triangle going down sends DualSense effects as a PS5 game would: trigger effects, a
// lightbar colour, the player index and (if the stream asked for haptics) 100 ms of haptics. "stop" ends it with a
// "fake_report" of what the helper received.

#include "vexelps.h"

#include <chiaki/thread.h>

#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define FAKE_PIN "12345678"
static const char FAKE_REGIST_KEY[16] = "a1b2c3d4"; // the rest zero
static const uint8_t FAKE_RP_KEY[16] = { 0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x1b, 0x1c, 0x1d, 0x1e, 0x1f };
static const uint8_t FAKE_MAC[6] = { 0x02, 0x00, 0x00, 0x00, 0x00, 0x05 };

typedef struct { size_t off, len; bool key; } Au;

static uint8_t *file_data;
static size_t file_size;
static Au *aus;
static size_t au_count;
static const char *video_path;

static ChiakiThread thread;
static bool running;
static ChiakiMutex lock;
static ChiakiCond cond;
static bool stop_flag, standby_flag, keyframe_flag, lock_ready;
static unsigned fps = 60;
static bool ps5 = true;
static uint32_t pads, keyframes, last_buttons, rumbles, motion_pads, mic_packets;
static bool haptics_wanted, mic_on;

// What Triangle sends (the same as Vexel's own pretend helper, PsFakeHelper): left a resistance from zone 3 at
// strength 5, right a full-strength 40 Hz vibration.
static const uint8_t DEMO_LEFT[10] = { 0xF8, 0x03, 0x00, 0x48, 0x92, 0x24, 0x00, 0x00, 0x00, 0x00 };
static const uint8_t DEMO_RIGHT[10] = { 0xFF, 0x03, 0xFF, 0xFF, 0xFF, 0x3F, 0x00, 0x00, 0x28, 0x00 };
#define DEMO_HAPTICS_PACKETS 10
static uint64_t t0;

// ---- Annex-B access units ----------------------------------------------------------------------------------

static size_t next_start(const uint8_t *d, size_t n, size_t from, size_t *sc_len)
{
	for(size_t i = from; i + 3 <= n; i++)
		if(d[i] == 0 && d[i + 1] == 0)
		{
			if(d[i + 2] == 1) { *sc_len = 3; return i; }
			if(i + 4 <= n && d[i + 2] == 0 && d[i + 3] == 1) { *sc_len = 4; return i; }
		}
	*sc_len = 0;
	return n;
}

// Splits at an access unit delimiter, a parameter set or a slice that starts a picture (first_mb_in_slice 0).
static void split_aus(void)
{
	size_t cap = 64, start = SIZE_MAX, sc = 0;
	bool have_slice = false, key = false;
	aus = malloc(cap * sizeof(Au));
	for(size_t i = next_start(file_data, file_size, 0, &sc); i < file_size;)
	{
		size_t nal = i + sc, next_sc = 0;
		size_t next = next_start(file_data, file_size, nal, &next_sc);
		if(nal >= file_size) break;
		int type = file_data[nal] & 0x1F;
		bool slice = type == 1 || type == 5;
		bool first_mb0 = slice && nal + 1 < file_size && (file_data[nal + 1] & 0x80);
		bool begins = type == 9 || ((type == 7 || type == 8 || type == 6) && have_slice) || (first_mb0 && have_slice);
		if(start == SIZE_MAX) start = i;
		else if(begins)
		{
			if(au_count == cap) { cap *= 2; aus = realloc(aus, cap * sizeof(Au)); }
			aus[au_count++] = (Au){ start, i - start, key };
			start = i;
			have_slice = false;
			key = false;
		}
		if(slice) have_slice = true;
		if(type == 5 || type == 7) key = true;
		i = next;
	}
	if(start != SIZE_MAX && have_slice)
	{
		if(au_count == cap) { cap += 1; aus = realloc(aus, cap * sizeof(Au)); }
		aus[au_count++] = (Au){ start, file_size - start, key };
	}
}

static bool load_video(void)
{
	if(!video_path || file_data) return file_data != NULL;
	FILE *f = fopen(video_path, "rb");
	if(!f) return false;
	fseek(f, 0, SEEK_END);
	long n = ftell(f);
	fseek(f, 0, SEEK_SET);
	if(n <= 0) { fclose(f); return false; }
	file_data = malloc((size_t)n);
	file_size = fread(file_data, 1, (size_t)n, f);
	fclose(f);
	split_aus();
	return au_count > 0;
}

// ---- the stream --------------------------------------------------------------------------------------------

static void *stream_main(void *user)
{
	uint32_t seq = 0, aseq = 0;
	size_t idx = 0;
	uint64_t next_video = vps_now_us(), next_audio = next_video, next_stats = next_video + 1000000;
	uint32_t frames_window = 0;
	uint8_t synth[64];
	chiaki_mutex_lock(&lock);
	while(!stop_flag && !standby_flag)
	{
		uint64_t now = vps_now_us();
		bool want_key = keyframe_flag;
		keyframe_flag = false;
		chiaki_mutex_unlock(&lock);
		if(now >= next_video)
		{
			if(au_count > 0)
			{
				if(want_key)
				{
					// Back to the most recent keyframe at or before here, as a console sends a fresh IDR.
					size_t k = idx;
					while(k > 0 && !aus[k].key) k--;
					idx = aus[k].key ? k : 0;
				}
				Au *a = &aus[idx];
				vps_send_video(now - t0, seq++, a->key ? VPS_VIDEO_KEYFRAME : 0, 0, file_data + a->off, a->len);
				idx = (idx + 1) % au_count;
			}
			else
			{
				bool key = want_key || seq % (fps ? fps : 60) == 0;
				memset(synth, 0, sizeof(synth));
				synth[2] = 0; synth[3] = 1; // 00 00 00 01
				synth[4] = key ? 0x65 : 0x41;
				for(size_t i = 5; i < sizeof(synth); i++) synth[i] = (uint8_t)(seq + i);
				vps_send_video(now - t0, seq++, key ? VPS_VIDEO_KEYFRAME : 0, 0, synth, sizeof(synth));
			}
			frames_window++;
			next_video += 1000000u / (fps ? fps : 60);
			if(next_video < now) next_video = now; // fell behind: don't burst
		}
		if(now >= next_audio)
		{
			// Opus: one TOC byte (CELT, fullband, 20 ms, stereo) and no frame data: silence.
			static const uint8_t silence[] = { 0xFC };
			vps_send_audio(now - t0, aseq++, silence, sizeof(silence));
			next_audio += 20000;
		}
		if(now >= next_stats)
		{
			VpsJw w;
			vps_jw_begin(&w, "stats");
			vps_jw_num(&w, "bitrate_mbps", 1.5);
			vps_jw_num(&w, "packet_loss", 0);
			vps_jw_num(&w, "frames", frames_window);
			vps_jw_num(&w, "frames_lost", 0);
			vps_jw_num(&w, "rtt_ms", 1);
			vps_jw_send(&w);
			frames_window = 0;
			next_stats += 1000000;
		}
		uint64_t wake = next_video < next_audio ? next_video : next_audio;
		uint64_t after = vps_now_us();
		uint64_t ms = wake > after ? (wake - after) / 1000 : 0;
		chiaki_mutex_lock(&lock);
		if(ms > 0 && !stop_flag && !standby_flag && !keyframe_flag)
			chiaki_cond_timedwait(&cond, &lock, ms);
	}
	bool standby = standby_flag;
	chiaki_mutex_unlock(&lock);
	VpsJw w;
	vps_jw_begin(&w, "quit");
	vps_jw_str(&w, "reason", standby ? "shutdown" : "stopped");
	vps_jw_bool(&w, "error", false);
	vps_jw_str(&w, "message", standby ? "The console went to rest mode" : "Stopped");
	vps_jw_send(&w);
	return NULL;
}

static void join_stream(void)
{
	if(!running) return;
	chiaki_mutex_lock(&lock);
	stop_flag = true;
	chiaki_cond_signal(&cond);
	chiaki_mutex_unlock(&lock);
	chiaki_thread_join(&thread, NULL);
	running = false;
}

static void report(void)
{
	VpsJw w;
	vps_jw_begin(&w, "fake_report");
	vps_jw_num(&w, "pads", pads);
	vps_jw_num(&w, "last_buttons", last_buttons);
	vps_jw_num(&w, "keyframe_requests", keyframes);
	vps_jw_num(&w, "rumbles", rumbles);
	vps_jw_num(&w, "motion_pads", motion_pads);
	vps_jw_num(&w, "mic_packets", mic_packets);
	vps_jw_bool(&w, "mic_on", mic_on);
	vps_jw_send(&w);
}

static bool creds_ok(const VpsJson *m)
{
	uint8_t rk[16] = { 0 }, rp[16] = { 0 };
	size_t rpn = 0;
	return vps_hex_decode(vps_json_str(m, "regist_key"), rk, sizeof(rk), NULL) && !memcmp(rk, FAKE_REGIST_KEY, sizeof(rk))
		&& vps_hex_decode(vps_json_str(m, "rp_key"), rp, sizeof(rp), &rpn) && rpn == 16 && !memcmp(rp, FAKE_RP_KEY, 16);
}

static bool fake_command(const VpsJson *m, const char *type)
{
	if(!lock_ready)
	{
		chiaki_mutex_init(&lock, false);
		chiaki_cond_init(&cond);
		lock_ready = true;
	}
	const char *console = vps_json_str(m, "console");
	if(!strcmp(type, "register"))
	{
		const char *pin = vps_json_str(m, "pin");
		if(!vps_json_str(m, "host") || !vps_json_str(m, "account_id"))
			vps_send_error("register", "bad_request", "register needs host, console, account_id and an 8-digit pin.");
		else if(!pin || strcmp(pin, FAKE_PIN))
			vps_send_error("register", "failed", "The console didn't accept the pairing. Check the PIN (each one lasts about five minutes) and your PSN account ID, then try again.");
		else
		{
			bool is5 = !console || strcmp(console, "ps4");
			VpsJw w;
			vps_jw_begin(&w, "registered");
			vps_jw_str(&w, "console", is5 ? "ps5" : "ps4");
			vps_jw_num(&w, "target", is5 ? 1000100 : 1000);
			vps_jw_str(&w, "nickname", is5 ? "Fake PS5" : "Fake PS4");
			vps_jw_hex(&w, "mac", FAKE_MAC, sizeof(FAKE_MAC));
			vps_jw_hex(&w, "regist_key", (const uint8_t *)FAKE_REGIST_KEY, sizeof(FAKE_REGIST_KEY));
			vps_jw_hex(&w, "rp_key", FAKE_RP_KEY, sizeof(FAKE_RP_KEY));
			vps_jw_num(&w, "rp_key_type", 0);
			vps_jw_send(&w);
		}
	}
	else if(!strcmp(type, "wake"))
	{
		VpsJw w;
		vps_jw_begin(&w, "woken");
		vps_jw_send(&w);
	}
	else if(!strcmp(type, "stream"))
	{
		join_stream();
		if(!vps_json_str(m, "host") || !creds_ok(m))
		{
			// What the console does with keys it doesn't know.
			VpsJw w;
			vps_jw_begin(&w, "connecting");
			vps_jw_send(&w);
			vps_jw_begin(&w, "quit");
			vps_jw_str(&w, "reason", "refused");
			vps_jw_bool(&w, "error", true);
			vps_jw_str(&w, "message", "The console refused the session");
			vps_jw_send(&w);
			return true;
		}
		ps5 = !console || strcmp(console, "ps4");
		fps = (unsigned)vps_json_num(m, "fps", 60);
		if(fps < 1 || fps > 240) fps = 60;
		if(video_path && !load_video()) vps_send_log("warn", "--fake-video: couldn't read that file; sending synthetic frames");
		pads = keyframes = last_buttons = rumbles = motion_pads = mic_packets = 0;
		mic_on = false;
		haptics_wanted = vps_json_bool(m, "haptics", false);
		stop_flag = standby_flag = keyframe_flag = false;
		t0 = vps_now_us();
		VpsJw w;
		vps_jw_begin(&w, "connecting");
		vps_jw_send(&w);
		vps_jw_begin(&w, "connected");
		vps_jw_num(&w, "width", vps_json_num(m, "width", 1920));
		vps_jw_num(&w, "height", vps_json_num(m, "height", 1080));
		vps_jw_num(&w, "fps", fps);
		vps_jw_num(&w, "bitrate_kbps", vps_json_num(m, "bitrate_kbps", 15000));
		vps_jw_str(&w, "codec", "h264");
		vps_jw_send(&w);
		vps_jw_begin(&w, "audio_format");
		vps_jw_str(&w, "codec", "opus");
		vps_jw_num(&w, "channels", 2);
		vps_jw_num(&w, "rate", 48000);
		vps_jw_num(&w, "frame_size", 960);
		vps_jw_send(&w);
		running = chiaki_thread_create(&thread, stream_main, NULL) == CHIAKI_ERR_SUCCESS;
	}
	else if(!strcmp(type, "keyframe"))
	{
		chiaki_mutex_lock(&lock);
		keyframes++;
		keyframe_flag = true;
		chiaki_cond_signal(&cond);
		chiaki_mutex_unlock(&lock);
	}
	else if(!strcmp(type, "standby"))
	{
		chiaki_mutex_lock(&lock);
		standby_flag = true;
		chiaki_cond_signal(&cond);
		chiaki_mutex_unlock(&lock);
	}
	else if(!strcmp(type, "stop"))
	{
		bool was = running;
		join_stream();
		if(was) report();
	}
	else if(!strcmp(type, "mic"))
	{
		if(running) mic_on = vps_json_bool(m, "on", false);
	}
	else if(!strcmp(type, "cancel") || !strcmp(type, "login_pin")) {}
	else if(!strcmp(type, "exit")) return false;
	else vps_send_error(type, "unknown_command", "vexel-ps doesn't know that command.");
	return true;
}

static void demo_effects(void)
{
	VpsJw w;
	vps_jw_begin(&w, "trigger_effects");
	vps_jw_num(&w, "type_left", 0x21);
	vps_jw_num(&w, "type_right", 0x26);
	vps_jw_bytes(&w, "left", DEMO_LEFT, sizeof(DEMO_LEFT));
	vps_jw_bytes(&w, "right", DEMO_RIGHT, sizeof(DEMO_RIGHT));
	vps_jw_send(&w);
	vps_jw_begin(&w, "led");
	vps_jw_num(&w, "r", 255);
	vps_jw_num(&w, "g", 0);
	vps_jw_num(&w, "b", 64);
	vps_jw_send(&w);
	vps_jw_begin(&w, "player_index");
	vps_jw_num(&w, "index", 1);
	vps_jw_send(&w);
	if(!haptics_wanted) return;
	// A 150 Hz buzz on both actuators: 30 stereo frames at 3 kHz per 10 ms packet.
	for(int k = 0; k < DEMO_HAPTICS_PACKETS; k++)
	{
		uint8_t pcm[120];
		for(int i = 0; i < 30; i++)
		{
			int16_t v = (int16_t)lround(12000.0 * sin(2.0 * 3.14159265358979323846 * 150.0 * (k * 30 + i) / 3000.0));
			pcm[i * 4] = pcm[i * 4 + 2] = (uint8_t)(v & 0xff);
			pcm[i * 4 + 1] = pcm[i * 4 + 3] = (uint8_t)((uint16_t)v >> 8);
		}
		vps_send_haptics((uint64_t)k * 10000u, (uint32_t)k, pcm, sizeof(pcm));
	}
}

static void fake_mic(const uint8_t *opus, size_t size)
{
	if(running && mic_on && size == VPS_MIC_PACKET) mic_packets++;
}

static void fake_pad(const VpsPad *p)
{
	if(!running) return;
	bool cross_down = (p->buttons & VPS_BTN_CROSS) && !(last_buttons & VPS_BTN_CROSS);
	bool triangle_down = (p->buttons & VPS_BTN_TRIANGLE) && !(last_buttons & VPS_BTN_TRIANGLE);
	pads++;
	if(p->has_motion) motion_pads++;
	last_buttons = p->buttons;
	if(triangle_down) demo_effects();
	if(cross_down)
	{
		rumbles++;
		VpsJw w;
		vps_jw_begin(&w, "rumble");
		vps_jw_num(&w, "left", 200);
		vps_jw_num(&w, "right", 100);
		vps_jw_send(&w);
	}
}

static void fake_shutdown(void) { join_stream(); }

static const VpsMode fake = { fake_command, fake_pad, fake_mic, fake_shutdown };

const VpsMode *vps_fake_mode(const char *path)
{
	video_path = path;
	return &fake;
}

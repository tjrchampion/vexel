// SPDX-License-Identifier: AGPL-3.0-only WITH OpenSSL exception (see LICENSE)
//
// The real mode: pairing, wake and streaming through chiaki-ng's library.

#include "vexelps.h"

#include <chiaki/audiosender.h>
#include <chiaki/base64.h>
#include <chiaki/common.h>
#include <chiaki/controller.h>
#include <chiaki/discovery.h>
#include <chiaki/log.h>
#include <chiaki/orientation.h>
#include <chiaki/regist.h>
#include <chiaki/session.h>
#include <chiaki/thread.h>

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static ChiakiLog chiaki_log_;
static bool log_ready;

// Session state (one operation at a time).
static ChiakiRegist regist;
static bool regist_active;

static ChiakiSession session;
static bool session_active, session_ps5, session_hevc;
static uint64_t session_t0;
static uint32_t video_seq, audio_seq;
static ChiakiMutex pad_lock;
static ChiakiControllerState pad_state;
static int8_t touch_ids[2] = { -1, -1 };
static ChiakiOrientationTracker orient;
static ChiakiAccelNewZero accel_zero;
static volatile bool keyframe_wanted;
static volatile bool session_connected;
static uint32_t haptics_seq;
// The microphone: a sender made on the first "mic", the console told once that a microphone is connected.
static ChiakiAudioSender *mic_sender;
static bool mic_connected, mic_on;

static ChiakiThread stats_thread;
static bool stats_running;
static ChiakiMutex stats_lock;
static ChiakiCond stats_cond;
static bool stats_stop;
static volatile uint32_t frames_received, frames_lost_total;

static void log_cb(ChiakiLogLevel level, const char *msg, void *user)
{
	const char *l = level == CHIAKI_LOG_ERROR ? "error" : level == CHIAKI_LOG_WARNING ? "warn"
		: level == CHIAKI_LOG_INFO ? "info" : "debug";
	vps_send_log(l, msg);
}

static void ensure_log(void)
{
	if(log_ready) return;
	const char *verbose = getenv("VEXEL_PS_VERBOSE");
	uint32_t mask = CHIAKI_LOG_ERROR | CHIAKI_LOG_WARNING | CHIAKI_LOG_INFO;
	if(verbose && *verbose == '1') mask = CHIAKI_LOG_ALL & ~CHIAKI_LOG_VERBOSE;
	chiaki_log_init(&chiaki_log_, mask, log_cb, NULL);
	chiaki_mutex_init(&pad_lock, false);
	chiaki_mutex_init(&stats_lock, false);
	chiaki_cond_init(&stats_cond);
	log_ready = true;
}

static bool is_ps5(const VpsJson *m)
{
	const char *c = vps_json_str(m, "console");
	return !c || strcmp(c, "ps4") != 0;
}

static bool account_id(const VpsJson *m, uint8_t out[CHIAKI_PSN_ACCOUNT_ID_SIZE])
{
	const char *b64 = vps_json_str(m, "account_id");
	memset(out, 0, CHIAKI_PSN_ACCOUNT_ID_SIZE);
	if(!b64) return false;
	uint8_t buf[32];
	size_t n = sizeof(buf);
	if(chiaki_base64_decode(b64, strlen(b64), buf, &n) != CHIAKI_ERR_SUCCESS || n != CHIAKI_PSN_ACCOUNT_ID_SIZE)
		return false;
	memcpy(out, buf, CHIAKI_PSN_ACCOUNT_ID_SIZE);
	return true;
}

// ---- register ----------------------------------------------------------------------------------------------

static void regist_cb(ChiakiRegistEvent *event, void *user)
{
	switch(event->type)
	{
		case CHIAKI_REGIST_EVENT_TYPE_FINISHED_SUCCESS:
		{
			ChiakiRegisteredHost *h = event->registered_host;
			VpsJw w;
			vps_jw_begin(&w, "registered");
			vps_jw_str(&w, "console", chiaki_target_is_ps5(h->target) ? "ps5" : "ps4");
			vps_jw_num(&w, "target", h->target);
			vps_jw_str(&w, "nickname", h->server_nickname);
			vps_jw_hex(&w, "mac", h->server_mac, sizeof(h->server_mac));
			vps_jw_hex(&w, "regist_key", (const uint8_t *)h->rp_regist_key, sizeof(h->rp_regist_key));
			vps_jw_hex(&w, "rp_key", h->rp_key, sizeof(h->rp_key));
			vps_jw_num(&w, "rp_key_type", h->rp_key_type);
			vps_jw_send(&w);
			break;
		}
		case CHIAKI_REGIST_EVENT_TYPE_FINISHED_CANCELED:
			vps_send_error("register", "canceled", "Pairing was canceled.");
			break;
		default:
			vps_send_error("register", "failed",
				"The console didn't accept the pairing. Check the PIN (each one lasts about five minutes) and your PSN account ID, then try again.");
			break;
	}
}

static void finish_regist(void)
{
	if(!regist_active) return;
	chiaki_regist_stop(&regist);
	chiaki_regist_fini(&regist);
	regist_active = false;
}

static void cmd_register(const VpsJson *m)
{
	finish_regist();
	const char *host = vps_json_str(m, "host");
	const char *pin = vps_json_str(m, "pin");
	if(!host || !pin || strlen(pin) != 8)
	{
		vps_send_error("register", "bad_request", "register needs host, console, account_id and an 8-digit pin.");
		return;
	}
	ChiakiRegistInfo info;
	memset(&info, 0, sizeof(info));
	bool ps5 = is_ps5(m);
	info.target = (ChiakiTarget)vps_json_num(m, "target", ps5 ? CHIAKI_TARGET_PS5_1 : CHIAKI_TARGET_PS4_10);
	info.host = host;
	info.broadcast = false;
	info.psn_online_id = NULL;
	if(!account_id(m, info.psn_account_id))
	{
		vps_send_error("register", "bad_account", "The PSN account ID should be 8 bytes in base64 (12 characters ending in \"=\").");
		return;
	}
	info.pin = (uint32_t)strtoul(pin, NULL, 10);
	info.console_pin = 0;
	info.holepunch_info = NULL;
	info.rudp = NULL;
	ChiakiErrorCode err = chiaki_regist_start(&regist, &chiaki_log_, &info, regist_cb, NULL);
	if(err != CHIAKI_ERR_SUCCESS)
	{
		vps_send_error("register", "start", chiaki_error_string(err));
		return;
	}
	regist_active = true;
}

// ---- wake --------------------------------------------------------------------------------------------------

static void cmd_wake(const VpsJson *m)
{
	const char *host = vps_json_str(m, "host");
	uint8_t key[CHIAKI_SESSION_AUTH_SIZE + 1];
	memset(key, 0, sizeof(key));
	if(!host || !vps_hex_decode(vps_json_str(m, "regist_key"), key, CHIAKI_SESSION_AUTH_SIZE, NULL))
	{
		vps_send_error("wake", "bad_request", "wake needs host, console and regist_key (hex).");
		return;
	}
	// The wake credential is the registration key's text (hex digits) read as a number.
	char *end = NULL;
	size_t len = strlen((const char *)key);
	unsigned long long credential = strtoull((const char *)key, &end, 16);
	if(len == 0 || len > 8 || !end || *end)
	{
		vps_send_error("wake", "bad_key", "That registration key can't wake the console. Pair it again.");
		return;
	}
	ChiakiErrorCode err = chiaki_discovery_wakeup(&chiaki_log_, NULL, host, (uint64_t)credential, is_ps5(m));
	if(err != CHIAKI_ERR_SUCCESS)
	{
		vps_send_error("wake", "send", chiaki_error_string(err));
		return;
	}
	VpsJw w;
	vps_jw_begin(&w, "woken");
	vps_jw_send(&w);
}

// ---- stream ------------------------------------------------------------------------------------------------

static const char *quit_code(ChiakiQuitReason r)
{
	switch(r)
	{
		case CHIAKI_QUIT_REASON_STOPPED: return "stopped";
		case CHIAKI_QUIT_REASON_SESSION_REQUEST_CONNECTION_REFUSED: return "refused";
		case CHIAKI_QUIT_REASON_SESSION_REQUEST_RP_IN_USE: return "in_use";
		case CHIAKI_QUIT_REASON_SESSION_REQUEST_RP_CRASH: return "crashed";
		case CHIAKI_QUIT_REASON_SESSION_REQUEST_RP_VERSION_MISMATCH: return "version";
		case CHIAKI_QUIT_REASON_CTRL_CONNECT_FAILED:
		case CHIAKI_QUIT_REASON_CTRL_CONNECTION_REFUSED: return "unreachable";
		case CHIAKI_QUIT_REASON_STREAM_CONNECTION_REMOTE_DISCONNECTED: return "disconnected";
		case CHIAKI_QUIT_REASON_STREAM_CONNECTION_REMOTE_SHUTDOWN: return "shutdown";
		case CHIAKI_QUIT_REASON_PSN_REGIST_FAILED: return "regist";
		default: return "unknown";
	}
}

static void event_cb(ChiakiEvent *e, void *user)
{
	VpsJw w;
	switch(e->type)
	{
		case CHIAKI_EVENT_CONNECTED:
		{
			session_connected = true;
			ChiakiConnectVideoProfile *p = &session.connect_info.video_profile;
			vps_jw_begin(&w, "connected");
			vps_jw_num(&w, "width", p->width);
			vps_jw_num(&w, "height", p->height);
			vps_jw_num(&w, "fps", p->max_fps);
			vps_jw_num(&w, "bitrate_kbps", p->bitrate);
			vps_jw_str(&w, "codec", p->codec == CHIAKI_CODEC_H264 ? "h264" : p->codec == CHIAKI_CODEC_H265 ? "hevc" : "hevc_hdr");
			vps_jw_send(&w);
			break;
		}
		case CHIAKI_EVENT_LOGIN_PIN_REQUEST:
			vps_jw_begin(&w, "login_pin_request");
			vps_jw_bool(&w, "incorrect", e->login_pin_request.pin_incorrect);
			vps_jw_send(&w);
			break;
		case CHIAKI_EVENT_NICKNAME_RECEIVED:
			vps_jw_begin(&w, "nickname");
			vps_jw_str(&w, "nickname", e->server_nickname);
			vps_jw_send(&w);
			break;
		case CHIAKI_EVENT_RUMBLE:
			vps_jw_begin(&w, "rumble");
			vps_jw_num(&w, "left", e->rumble.left);
			vps_jw_num(&w, "right", e->rumble.right);
			vps_jw_send(&w);
			break;
		case CHIAKI_EVENT_TRIGGER_EFFECTS:
			vps_jw_begin(&w, "trigger_effects");
			vps_jw_num(&w, "type_left", e->trigger_effects.type_left);
			vps_jw_num(&w, "type_right", e->trigger_effects.type_right);
			vps_jw_bytes(&w, "left", e->trigger_effects.left, sizeof(e->trigger_effects.left));
			vps_jw_bytes(&w, "right", e->trigger_effects.right, sizeof(e->trigger_effects.right));
			vps_jw_send(&w);
			break;
		case CHIAKI_EVENT_LED_COLOR:
			vps_jw_begin(&w, "led");
			vps_jw_num(&w, "r", e->led_state[0]);
			vps_jw_num(&w, "g", e->led_state[1]);
			vps_jw_num(&w, "b", e->led_state[2]);
			vps_jw_send(&w);
			break;
		case CHIAKI_EVENT_PLAYER_INDEX:
			vps_jw_begin(&w, "player_index");
			vps_jw_num(&w, "index", e->player_index);
			vps_jw_send(&w);
			break;
		case CHIAKI_EVENT_HAPTIC_INTENSITY:
		case CHIAKI_EVENT_TRIGGER_INTENSITY:
			// The console's DualSense settings: 0 off, 1 strong, 2 medium, 3 weak.
			vps_jw_begin(&w, "dualsense_intensity");
			vps_jw_num(&w, e->type == CHIAKI_EVENT_HAPTIC_INTENSITY ? "haptics" : "triggers", e->intensity);
			vps_jw_send(&w);
			break;
		case CHIAKI_EVENT_MOTION_RESET:
			chiaki_mutex_lock(&pad_lock);
			chiaki_orientation_tracker_init(&orient);
			chiaki_mutex_unlock(&pad_lock);
			break;
		case CHIAKI_EVENT_QUIT:
			vps_jw_begin(&w, "quit");
			vps_jw_str(&w, "reason", quit_code(e->quit.reason));
			vps_jw_bool(&w, "error", chiaki_quit_reason_is_error(e->quit.reason));
			vps_jw_str(&w, "message", e->quit.reason_str ? e->quit.reason_str : chiaki_quit_reason_string(e->quit.reason));
			vps_jw_send(&w);
			break;
		default:
			break;
	}
}

static bool video_cb(uint8_t *buf, size_t size, int32_t frames_lost, bool recovered, void *user)
{
	uint8_t flags = 0;
	if(vps_is_keyframe(buf, size, session_hevc)) flags |= VPS_VIDEO_KEYFRAME;
	if(recovered) flags |= VPS_VIDEO_RECOVERED;
	if(session_hevc) flags |= VPS_VIDEO_HEVC;
	frames_received++;
	frames_lost_total += (uint32_t)(frames_lost > 0 ? frames_lost : 0);
	vps_send_video(vps_now_us() - session_t0, video_seq++, flags, (uint16_t)(frames_lost > 0xFFFF ? 0xFFFF : frames_lost), buf, size);
	if(keyframe_wanted)
	{
		// Reporting this frame as corrupt makes the console send a fresh keyframe.
		keyframe_wanted = false;
		return false;
	}
	return true;
}

static void audio_header_cb(ChiakiAudioHeader *h, void *user)
{
	VpsJw w;
	vps_jw_begin(&w, "audio_format");
	vps_jw_str(&w, "codec", "opus");
	vps_jw_num(&w, "channels", h->channels);
	vps_jw_num(&w, "rate", h->rate);
	vps_jw_num(&w, "frame_size", h->frame_size);
	vps_jw_send(&w);
}

static void audio_frame_cb(uint8_t *buf, size_t size, void *user)
{
	vps_send_audio(vps_now_us() - session_t0, audio_seq++, buf, size);
}

// Haptics: raw PCM as the console sends it (3 kHz stereo s16le, 10 ms a packet), passed on unchanged.
static void haptics_frame_cb(uint8_t *buf, size_t size, void *user)
{
	vps_send_haptics(vps_now_us() - session_t0, haptics_seq++, buf, size);
}

static void *stats_main(void *user)
{
	uint32_t last_frames = 0, last_lost = 0;
	chiaki_mutex_lock(&stats_lock);
	while(!stats_stop)
	{
		chiaki_cond_timedwait(&stats_cond, &stats_lock, 1000);
		if(stats_stop) break;
		uint32_t f = frames_received, l = frames_lost_total;
		VpsJw w;
		vps_jw_begin(&w, "stats");
		vps_jw_num(&w, "bitrate_mbps", session.stream_connection.measured_bitrate);
		vps_jw_num(&w, "packet_loss", session.stream_connection.congestion_control.packet_loss);
		vps_jw_num(&w, "frames", f - last_frames);
		vps_jw_num(&w, "frames_lost", l - last_lost);
		vps_jw_num(&w, "rtt_ms", (double)session.rtt_us / 1000.0);
		vps_jw_send(&w);
		last_frames = f;
		last_lost = l;
	}
	chiaki_mutex_unlock(&stats_lock);
	return NULL;
}

static void finish_session(void)
{
	if(!session_active) return;
	if(stats_running)
	{
		chiaki_mutex_lock(&stats_lock);
		stats_stop = true;
		chiaki_cond_signal(&stats_cond);
		chiaki_mutex_unlock(&stats_lock);
		chiaki_thread_join(&stats_thread, NULL);
		stats_running = false;
	}
	chiaki_session_stop(&session);
	chiaki_session_join(&session);
	if(mic_sender)
	{
		chiaki_audio_sender_free(mic_sender);
		mic_sender = NULL;
	}
	mic_connected = mic_on = false;
	session_connected = false;
	chiaki_session_fini(&session);
	session_active = false;
}

// "mic" {on}: the first time, a sender and the console told a microphone is connected; then unmute or mute.
// (chiaki-ng's toggle takes true to unmute.)
static void cmd_mic(const VpsJson *m)
{
	if(!session_active || !session_connected)
	{
		vps_send_error("mic", "not_streaming", "The microphone can only be turned on during a stream.");
		return;
	}
	bool on = vps_json_bool(m, "on", false);
	if(on && !mic_sender)
	{
		mic_sender = chiaki_audio_sender_new(&chiaki_log_, &session);
		if(!mic_sender)
		{
			vps_send_error("mic", "failed", "Couldn't set up the microphone.");
			return;
		}
	}
	if(on && !mic_connected)
	{
		if(chiaki_session_connect_microphone(&session) != CHIAKI_ERR_SUCCESS)
		{
			vps_send_error("mic", "failed", "The console didn't take the microphone.");
			return;
		}
		mic_connected = true;
	}
	if(mic_connected) chiaki_session_toggle_microphone(&session, on);
	mic_on = on && mic_connected;
}

static void on_mic(const uint8_t *opus, size_t size)
{
	// Remote Play takes exactly 40-byte packets; anything else (silence, a different encoder) is dropped.
	if(!mic_sender || !mic_on || size != VPS_MIC_PACKET) return;
	chiaki_audio_sender_opus_data(mic_sender, (uint8_t *)opus, size);
}

static void cmd_stream(const VpsJson *m)
{
	finish_session();
	const char *host = vps_json_str(m, "host");
	ChiakiConnectInfo ci;
	memset(&ci, 0, sizeof(ci));
	size_t rk_len = 0, rp_len = 0;
	if(!host || !vps_hex_decode(vps_json_str(m, "regist_key"), (uint8_t *)ci.regist_key, sizeof(ci.regist_key), &rk_len)
		|| !vps_hex_decode(vps_json_str(m, "rp_key"), ci.morning, sizeof(ci.morning), &rp_len) || rp_len != sizeof(ci.morning))
	{
		vps_send_error("stream", "bad_request", "stream needs host, console, regist_key and rp_key (hex, from register).");
		return;
	}
	ci.ps5 = is_ps5(m);
	ci.host = host;
	const char *codec = vps_json_str(m, "codec");
	ChiakiCodec c = CHIAKI_CODEC_H264;
	if(codec && !strcmp(codec, "hevc")) c = CHIAKI_CODEC_H265;
	else if(codec && !strcmp(codec, "hevc_hdr")) c = CHIAKI_CODEC_H265_HDR;
	if(!ci.ps5) c = CHIAKI_CODEC_H264; // a PS4 only sends H.264
	ci.video_profile.width = (unsigned)vps_json_num(m, "width", 1920);
	ci.video_profile.height = (unsigned)vps_json_num(m, "height", 1080);
	ci.video_profile.max_fps = (unsigned)vps_json_num(m, "fps", 60);
	ci.video_profile.bitrate = (unsigned)vps_json_num(m, "bitrate_kbps", 15000);
	ci.video_profile.codec = c;
	ci.video_profile_auto_downgrade = true;
	ci.enable_keyboard = false;
	ci.enable_dualsense = vps_json_bool(m, "dualsense", true);
	ci.auto_regist = false;
	ci.holepunch_session = NULL;
	ci.rudp_sock = NULL;
	account_id(m, ci.psn_account_id);
	ci.packet_loss_max = vps_json_num(m, "packet_loss_max", 0.05);

	ChiakiErrorCode err = chiaki_session_init(&session, &ci, &chiaki_log_);
	if(err != CHIAKI_ERR_SUCCESS)
	{
		vps_send_error("stream", "init", chiaki_error_string(err));
		return;
	}
	session_ps5 = ci.ps5;
	session_hevc = chiaki_codec_is_h265(c);
	session_connected = false;
	haptics_seq = 0;
	session_t0 = vps_now_us();
	video_seq = audio_seq = 0;
	frames_received = frames_lost_total = 0;
	keyframe_wanted = false;
	chiaki_controller_state_set_idle(&pad_state);
	touch_ids[0] = touch_ids[1] = -1;
	chiaki_orientation_tracker_init(&orient);
	chiaki_accel_new_zero_set_inactive(&accel_zero, false);

	chiaki_session_set_event_cb(&session, event_cb, NULL);
	chiaki_session_set_video_sample_cb(&session, video_cb, NULL);
	ChiakiAudioSink sink;
	memset(&sink, 0, sizeof(sink));
	sink.header_cb = audio_header_cb;
	sink.frame_cb = audio_frame_cb;
	chiaki_session_set_audio_sink(&session, &sink);
	if(ci.enable_dualsense && vps_json_bool(m, "haptics", false))
	{
		ChiakiAudioSink haptics;
		memset(&haptics, 0, sizeof(haptics));
		haptics.frame_cb = haptics_frame_cb;
		chiaki_session_set_haptics_sink(&session, &haptics);
	}

	err = chiaki_session_start(&session);
	if(err != CHIAKI_ERR_SUCCESS)
	{
		chiaki_session_fini(&session);
		vps_send_error("stream", "start", chiaki_error_string(err));
		return;
	}
	session_active = true;
	stats_stop = false;
	stats_running = chiaki_thread_create(&stats_thread, stats_main, NULL) == CHIAKI_ERR_SUCCESS;
	VpsJw w;
	vps_jw_begin(&w, "connecting");
	vps_jw_send(&w);
}

static uint32_t map_buttons(uint32_t b)
{
	static const struct { uint32_t from, to; } map[] = {
		{ VPS_BTN_CROSS, CHIAKI_CONTROLLER_BUTTON_CROSS }, { VPS_BTN_CIRCLE, CHIAKI_CONTROLLER_BUTTON_MOON },
		{ VPS_BTN_SQUARE, CHIAKI_CONTROLLER_BUTTON_BOX }, { VPS_BTN_TRIANGLE, CHIAKI_CONTROLLER_BUTTON_PYRAMID },
		{ VPS_BTN_L1, CHIAKI_CONTROLLER_BUTTON_L1 }, { VPS_BTN_R1, CHIAKI_CONTROLLER_BUTTON_R1 },
		{ VPS_BTN_L3, CHIAKI_CONTROLLER_BUTTON_L3 }, { VPS_BTN_R3, CHIAKI_CONTROLLER_BUTTON_R3 },
		{ VPS_BTN_OPTIONS, CHIAKI_CONTROLLER_BUTTON_OPTIONS }, { VPS_BTN_CREATE, CHIAKI_CONTROLLER_BUTTON_SHARE },
		{ VPS_BTN_PS, CHIAKI_CONTROLLER_BUTTON_PS }, { VPS_BTN_TOUCHPAD, CHIAKI_CONTROLLER_BUTTON_TOUCHPAD },
		{ VPS_BTN_UP, CHIAKI_CONTROLLER_BUTTON_DPAD_UP }, { VPS_BTN_DOWN, CHIAKI_CONTROLLER_BUTTON_DPAD_DOWN },
		{ VPS_BTN_LEFT, CHIAKI_CONTROLLER_BUTTON_DPAD_LEFT }, { VPS_BTN_RIGHT, CHIAKI_CONTROLLER_BUTTON_DPAD_RIGHT },
	};
	uint32_t out = 0;
	for(size_t i = 0; i < sizeof(map) / sizeof(map[0]); i++)
		if(b & map[i].from) out |= map[i].to;
	return out;
}

static void on_pad(const VpsPad *p)
{
	if(!session_active) return;
	// The touchpad's own coordinates: DualSense 1919 x 1079, DualShock 4 1920 x 942.
	float max_x = session_ps5 ? 1919.0f : 1920.0f, max_y = session_ps5 ? 1079.0f : 942.0f;
	chiaki_mutex_lock(&pad_lock);
	ChiakiControllerState *s = &pad_state;
	s->buttons = map_buttons(p->buttons);
	s->left_x = p->lx; s->left_y = p->ly; s->right_x = p->rx; s->right_y = p->ry;
	s->l2_state = p->l2; s->r2_state = p->r2;
	for(int i = 0; i < 2; i++)
	{
		uint16_t x = (uint16_t)(p->touch[i].x / 65535.0f * max_x), y = (uint16_t)(p->touch[i].y / 65535.0f * max_y);
		if(p->touch[i].down)
		{
			if(touch_ids[i] < 0) touch_ids[i] = chiaki_controller_state_start_touch(s, x, y);
			else chiaki_controller_state_set_touch_pos(s, (uint8_t)touch_ids[i], x, y);
		}
		else if(touch_ids[i] >= 0)
		{
			chiaki_controller_state_stop_touch(s, (uint8_t)touch_ids[i]);
			touch_ids[i] = -1;
		}
	}
	if(p->has_motion)
	{
		// The sensor's own time when Vexel has it (so a resent state doesn't count as more turning), else arrival.
		uint32_t t = p->has_timestamp ? (uint32_t)p->timestamp_us : (uint32_t)(vps_now_us() - session_t0);
		chiaki_orientation_tracker_update(&orient, p->gyro[0], p->gyro[1], p->gyro[2],
			p->accel[0], p->accel[1], p->accel[2], &accel_zero, true, t);
		chiaki_orientation_tracker_apply_to_controller_state(&orient, s);
	}
	ChiakiControllerState copy = *s;
	chiaki_mutex_unlock(&pad_lock);
	chiaki_session_set_controller_state(&session, &copy);
}

static bool real_command(const VpsJson *m, const char *type)
{
	ensure_log();
	if(regist_active && strcmp(type, "cancel") != 0 && strcmp(type, "exit") != 0)
	{
		// A finished pairing's thread is still to be joined before anything else.
		finish_regist();
	}
	if(!strcmp(type, "register")) cmd_register(m);
	else if(!strcmp(type, "wake")) cmd_wake(m);
	else if(!strcmp(type, "stream")) cmd_stream(m);
	else if(!strcmp(type, "keyframe")) keyframe_wanted = true;
	else if(!strcmp(type, "standby"))
	{
		if(session_active) chiaki_session_goto_bed(&session);
	}
	else if(!strcmp(type, "login_pin"))
	{
		const char *pin = vps_json_str(m, "pin");
		if(session_active && pin) chiaki_session_set_login_pin(&session, (const uint8_t *)pin, strlen(pin));
	}
	else if(!strcmp(type, "mic")) cmd_mic(m);
	else if(!strcmp(type, "stop")) finish_session();
	else if(!strcmp(type, "cancel")) finish_regist();
	else if(!strcmp(type, "exit")) return false;
	else vps_send_error(type, "unknown_command", "vexel-ps doesn't know that command.");
	return true;
}

static void real_shutdown(void)
{
	finish_regist();
	finish_session();
}

static const VpsMode real = { real_command, on_pad, on_mic, real_shutdown };

const VpsMode *vps_real_mode(void)
{
	chiaki_lib_init();
	ensure_log();
	return &real;
}

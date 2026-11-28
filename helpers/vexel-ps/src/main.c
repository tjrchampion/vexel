// SPDX-License-Identifier: AGPL-3.0-only WITH OpenSSL exception (see LICENSE)
//
// vexel-ps: PlayStation Remote Play for Vexel, as a separate program built on chiaki-ng.
//
//   vexel-ps                      speak the pipe protocol on stdin / stdout (what Vexel runs)
//   vexel-ps --fake [--fake-video FILE]   the same protocol with a pretend console (testing; no network at all)
//   vexel-ps --self-test          check the protocol code and the chiaki-ng library, print the result, exit
//   vexel-ps --version            version, protocol and chiaki-ng commit
//   vexel-ps --source             where to get this program's source code (AGPL-3.0)

#include "vexelps.h"

#include <chiaki/base64.h>
#include <chiaki/common.h>
#include <chiaki/controller.h>
#include <chiaki/ecdh.h>
#include <chiaki/session.h>

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define SOURCE_URL "https://github.com/streetpea/chiaki-ng"

static void usage(void)
{
	fprintf(stderr,
		"vexel-ps %s: PlayStation Remote Play helper for Vexel (AGPL-3.0, based on chiaki-ng)\n"
		"  vexel-ps                 speak the Vexel pipe protocol on stdin/stdout\n"
		"  vexel-ps --fake [--fake-video FILE.h264]   pretend console (testing)\n"
		"  vexel-ps --self-test | --version | --source\n", VEXEL_PS_VERSION);
}

static void send_ready(bool fake)
{
	VpsJw w;
	vps_jw_begin(&w, "ready");
	vps_jw_str(&w, "version", VEXEL_PS_VERSION);
	vps_jw_num(&w, "protocol", VPS_PROTOCOL);
	vps_jw_str(&w, "chiaki", VEXEL_CHIAKI_COMMIT);
	vps_jw_bool(&w, "fake", fake);
	vps_jw_str(&w, "license", "AGPL-3.0-only WITH OpenSSL exception");
	vps_jw_str(&w, "source", SOURCE_URL);
	vps_jw_send(&w);
}

static int run(const VpsMode *mode, bool fake)
{
	vps_io_init();
	send_ready(fake);
	for(;;)
	{
		uint8_t kind = 0;
		uint32_t size = 0;
		bool bad = false;
		uint8_t *p = vps_read_frame(&kind, &size, &bad);
		if(!p)
		{
			if(bad) vps_send_error("protocol", "bad_frame", "A frame's length was out of range; closing.");
			break;
		}
		bool go_on = true;
		if(kind == VPS_KIND_CONTROL)
		{
			VpsJson *m = vps_json_parse((const char *)p, size);
			const char *type = m ? vps_json_str(m, "type") : NULL;
			if(!type) vps_send_error("protocol", "bad_json", "A control frame wasn't a JSON object with a \"type\".");
			else go_on = mode->command(m, type);
			vps_json_free(m);
		}
		else if(kind == VPS_KIND_PAD)
		{
			VpsPad pad;
			if(vps_parse_pad(p, size, &pad)) mode->pad(&pad);
		}
		else if(kind == VPS_KIND_MIC)
		{
			uint32_t seq;
			const uint8_t *opus;
			size_t n;
			if(vps_parse_mic(p, size, &seq, &opus, &n)) mode->mic(opus, n);
		}
		// Anything else is from a newer app: ignored.
		free(p);
		if(!go_on) break;
	}
	mode->shutdown();
	return 0;
}

// ---- --self-test -------------------------------------------------------------------------------------------

static int failures;
#define CHECK(cond, what) do { if(cond) fprintf(stderr, "  ok    %s\n", what); else { fprintf(stderr, "  FAIL  %s\n", what); failures++; } } while(0)

int vps_self_test(void)
{
	fprintf(stderr, "vexel-ps %s self-test (chiaki-ng %s)\n", VEXEL_PS_VERSION, VEXEL_CHIAKI_COMMIT);
	CHECK(chiaki_lib_init() == CHIAKI_ERR_SUCCESS, "chiaki-ng library initialises");

	const char *text = "{\"type\":\"stream\",\"host\":\"10.0.0.2\",\"fps\":60,\"dualsense\":true,\"nested\":{\"a\":[1,2]},\"s\":\"a\\\"b\\u00e9\"}";
	VpsJson *j = vps_json_parse(text, strlen(text));
	CHECK(j && !strcmp(vps_json_str(j, "type"), "stream") && vps_json_num(j, "fps", 0) == 60 && vps_json_bool(j, "dualsense", false)
		&& !strcmp(vps_json_str(j, "s"), "a\"b\xc3\xa9") && !vps_json_str(j, "nested"), "control JSON parses");
	vps_json_free(j);
	CHECK(vps_json_parse("[1]", 3) == NULL && vps_json_parse("{\"a\":", 5) == NULL, "malformed JSON is refused");

	VpsJw w;
	vps_jw_begin(&w, "x");
	vps_jw_str(&w, "m", "q\"\n");
	vps_jw_num(&w, "n", 2.5);
	uint8_t hb[2] = { 0xab, 0x01 };
	vps_jw_hex(&w, "h", hb, 2);
	char *out = vps_jw_end(&w);
	CHECK(out && !strcmp(out, "{\"type\":\"x\",\"m\":\"q\\\"\\u000a\",\"n\":2.5,\"h\":\"ab01\"}"), "control JSON writes");
	free(out);

	uint8_t pad[VPS_PAD_FULL] = { 0 };
	pad[0] = 0x01; pad[1] = 0x08;          // Cross, Touchpad
	pad[4] = 0x00; pad[5] = 0x80;          // lx = -32768
	pad[12] = 255;                         // L2
	pad[14] = 1; pad[16] = 0xff; pad[17] = 0x7f; // finger 0 down, x = 32767
	pad[26] = 1;                           // motion
	float g = 1.5f;
	memcpy(pad + 30, &g, 4);
	VpsPad p;
	CHECK(vps_parse_pad(pad, sizeof(pad), &p) && p.buttons == (VPS_BTN_CROSS | VPS_BTN_TOUCHPAD) && p.lx == -32768 && p.l2 == 255
		&& p.touch[0].down && p.touch[0].x == 32767 && !p.touch[1].down && p.has_motion && p.gyro[0] == 1.5f, "controller frame parses");
	CHECK(!vps_parse_pad(pad, VPS_PAD_BASE - 1, &p), "short controller frame is refused");
	CHECK(vps_parse_pad(pad, VPS_PAD_FULL, &p) && !p.has_timestamp, "motion without a timestamp");

	uint8_t stamped[VPS_PAD_STAMPED] = { 0 };
	memcpy(stamped, pad, VPS_PAD_FULL);
	stamped[26] = 3;                       // motion and its timestamp
	float az = 1.0f;
	memcpy(stamped + 50, &az, 4);          // accel z = 1 g
	stamped[54] = 0x40; stamped[55] = 0x42; stamped[56] = 0x0f; // 1,000,000 us
	stamped[58] = 0x01;                    // + 2^32 us
	CHECK(vps_parse_pad(stamped, sizeof(stamped), &p) && p.has_motion && p.accel[2] == 1.0f && p.has_timestamp
		&& p.timestamp_us == 1000000ull + (1ull << 32), "controller frame with a motion timestamp parses");
	CHECK(vps_parse_pad(stamped, VPS_PAD_FULL, &p) && p.has_motion && !p.has_timestamp, "a timestamp cut short is ignored");

	uint8_t mic[VPS_MIC_HEADER + VPS_MIC_PACKET] = { 7, 0, 0, 0, 0xab };
	uint32_t mseq = 0;
	const uint8_t *mop = NULL;
	size_t mn = 0;
	CHECK(vps_parse_mic(mic, sizeof(mic), &mseq, &mop, &mn) && mseq == 7 && mn == VPS_MIC_PACKET && mop[0] == 0xab
		&& !vps_parse_mic(mic, 3, &mseq, &mop, &mn), "microphone frame parses");

	VpsJw tw;
	uint8_t te[3] = { 0x21, 0xf8, 0x03 };
	vps_jw_begin(&tw, "trigger_effects");
	vps_jw_bytes(&tw, "left", te, 3);
	char *tout = vps_jw_end(&tw);
	CHECK(tout && !strcmp(tout, "{\"type\":\"trigger_effects\",\"left\":[33,248,3]}"), "trigger effect bytes write as a JSON array");
	free(tout);

	const uint8_t idr[] = { 0, 0, 0, 1, 0x67, 1, 0, 0, 1, 0x65, 2 }, p_slice[] = { 0, 0, 1, 0x41, 9 }, hevc_idr[] = { 0, 0, 1, 0x26, 1, 3 };
	CHECK(vps_is_keyframe(idr, sizeof(idr), false) && !vps_is_keyframe(p_slice, sizeof(p_slice), false)
		&& vps_is_keyframe(hevc_idr, sizeof(hevc_idr), true), "keyframes are recognised (H.264, HEVC)");

	uint8_t raw[8] = { 1, 2, 3, 4, 5, 6, 7, 8 }, back[16];
	char b64[16];
	size_t n = sizeof(back);
	CHECK(chiaki_base64_encode(raw, 8, b64, sizeof(b64)) == CHIAKI_ERR_SUCCESS && !strcmp(b64, "AQIDBAUGBwg=")
		&& chiaki_base64_decode(b64, strlen(b64), back, &n) == CHIAKI_ERR_SUCCESS && n == 8 && !memcmp(raw, back, 8), "account ID base64 (chiaki-ng)");

	ChiakiControllerState s;
	chiaki_controller_state_set_idle(&s);
	int8_t id = chiaki_controller_state_start_touch(&s, 100, 200);
	CHECK(id >= 0 && s.touches[0].x == 100 && s.touches[0].y == 200, "touchpad finger (chiaki-ng)");

	CHECK(chiaki_rp_version_string(CHIAKI_TARGET_PS5_1) != NULL && chiaki_rp_version_string(CHIAKI_TARGET_PS4_10) != NULL, "PS4 and PS5 protocol versions");

	ChiakiECDH a, b;
	uint8_t hk[16] = { 9 }, pa[128], sa[64], pb[128], sb[64], s1[32], s2[32];
	size_t pal = sizeof(pa), sal = sizeof(sa), pbl = sizeof(pb), sbl = sizeof(sb);
	bool ecdh_ok = chiaki_ecdh_init(&a) == CHIAKI_ERR_SUCCESS && chiaki_ecdh_init(&b) == CHIAKI_ERR_SUCCESS
		&& chiaki_ecdh_get_local_pub_key(&a, pa, &pal, hk, sa, &sal) == CHIAKI_ERR_SUCCESS
		&& chiaki_ecdh_get_local_pub_key(&b, pb, &pbl, hk, sb, &sbl) == CHIAKI_ERR_SUCCESS
		&& chiaki_ecdh_derive_secret(&a, s1, pb, pbl, hk, sb, sbl) == CHIAKI_ERR_SUCCESS
		&& chiaki_ecdh_derive_secret(&b, s2, pa, pal, hk, sa, sal) == CHIAKI_ERR_SUCCESS
		&& !memcmp(s1, s2, sizeof(s1));
	CHECK(ecdh_ok, "key exchange agrees (chiaki-ng with OpenSSL)");
	chiaki_ecdh_fini(&a);
	chiaki_ecdh_fini(&b);

	fprintf(stderr, failures ? "self-test FAILED (%d)\n" : "self-test passed\n", failures);
	return failures ? 1 : 0;
}

int main(int argc, char **argv)
{
	bool fake = false;
	const char *video = NULL;
	for(int i = 1; i < argc; i++)
	{
		if(!strcmp(argv[i], "--version"))
		{
			printf("vexel-ps %s protocol %d chiaki-ng %s\n", VEXEL_PS_VERSION, VPS_PROTOCOL, VEXEL_CHIAKI_COMMIT);
			return 0;
		}
		if(!strcmp(argv[i], "--source"))
		{
			printf("vexel-ps is free software under the GNU AGPL 3.0 (with the OpenSSL exception), based on chiaki-ng.\n"
				"Source: the helpers/vexel-ps folder of Vexel's repository, built against chiaki-ng %s from %s\n",
				VEXEL_CHIAKI_COMMIT, SOURCE_URL);
			return 0;
		}
		if(!strcmp(argv[i], "--self-test")) return vps_self_test();
		if(!strcmp(argv[i], "--fake")) fake = true;
		else if(!strcmp(argv[i], "--fake-video") && i + 1 < argc) video = argv[++i];
		else if(!strcmp(argv[i], "--help") || !strcmp(argv[i], "-h")) { usage(); return 0; }
		else { usage(); return 2; }
	}
	return run(fake ? vps_fake_mode(video) : vps_real_mode(), fake);
}

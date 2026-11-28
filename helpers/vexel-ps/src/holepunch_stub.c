// SPDX-License-Identifier: AGPL-3.0-only WITH OpenSSL exception (see LICENSE)
//
// Stands in for chiaki-ng's lib/src/remote/holepunch.c, which needs curl, json-c and miniupnpc for Remote Play over
// the internet through PSN. vexel-ps only streams on the local network, never creates a hole punching session, and
// so never reaches these; each one fails cleanly if it ever is.

#ifdef _WIN32
#include <winsock2.h>
#include <ws2tcpip.h>
#else
#include <netinet/in.h>
#include <arpa/inet.h>
#endif
#include <chiaki/remote/holepunch.h>
#include <string.h>

CHIAKI_EXPORT ChiakiHolepunchRegistInfo chiaki_get_regist_info(ChiakiHolepunchSession session)
{
	ChiakiHolepunchRegistInfo info;
	memset(&info, 0, sizeof(info));
	return info;
}

CHIAKI_EXPORT void chiaki_get_ps_selected_addr(ChiakiHolepunchSession session, char *ps_ip)
{
	if(ps_ip)
		ps_ip[0] = '\0';
}

CHIAKI_EXPORT uint16_t chiaki_get_ps_ctrl_port(ChiakiHolepunchSession session) { return 0; }

CHIAKI_EXPORT chiaki_socket_t *chiaki_get_holepunch_sock(ChiakiHolepunchSession session, ChiakiHolepunchPortType type) { return NULL; }

CHIAKI_EXPORT ChiakiErrorCode holepunch_session_create_offer(ChiakiHolepunchSession session) { return CHIAKI_ERR_UNINITIALIZED; }

CHIAKI_EXPORT ChiakiErrorCode chiaki_holepunch_session_punch_hole(ChiakiHolepunchSession session, ChiakiHolepunchPortType port_type)
{
	return CHIAKI_ERR_UNINITIALIZED;
}

CHIAKI_EXPORT void chiaki_holepunch_main_thread_cancel(ChiakiHolepunchSession session, bool bmain_thread) {}

CHIAKI_EXPORT void chiaki_holepunch_session_fini(ChiakiHolepunchSession session) {}

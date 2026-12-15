#include <enet/enet.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
/* Link timeouts. The game itself tolerates long silences (a minimised client, a busy server);
   the former 10 s limit dropped healthy sessions with "already online" on the next login. */
#define ZEUS_TIMEOUT_LIMIT 32
#define ZEUS_TIMEOUT_MIN 15000
#define ZEUS_TIMEOUT_MAX 60000

#define API __declspec(dllexport)
typedef struct {
    ENetHost *host; ENetPeer *peer;
    /* Packet throttle settings the other side asked for (THROTTLE_CONFIGURE), kept so they can be
       passed on: the game's request to its server would otherwise end at Zeus. */
    int requested; enet_uint32 requestedInterval, requestedAcceleration, requestedDeceleration;
    /* Lowest throttle ENet wanted since the last report (32 = nothing would have been dropped). */
    enet_uint32 lowestThrottle;
} ZeusHost;

/* ENet's packet throttle drops unreliable packets (movement, effects) whenever one round trip comes
   in noticeably slower than the last. Zeus adds a hop of its own, so its timing wobble alone would make
   ENet discard packets that a direct connection delivers. Zeus therefore never throttles: every packet
   it is handed goes on, exactly like the direct path. A THROTTLE_CONFIGURE received from the other
   side is remembered first, so it can be forwarded. */
static void zeus_keep_flowing(ZeusHost *z) {
    ENetPeer *p;
    /* Only on an established link: the handshake compares both sides' throttle settings and a
       mismatch rejects the connection. */
    if (!z || !(p = z->peer) || p->state != ENET_PEER_STATE_CONNECTED) return;
    if (p->packetThrottleDeceleration != 0) {
        if (p->packetThrottleInterval != ENET_PEER_PACKET_THROTTLE_INTERVAL ||
            p->packetThrottleAcceleration != ENET_PEER_PACKET_THROTTLE_ACCELERATION ||
            p->packetThrottleDeceleration != ENET_PEER_PACKET_THROTTLE_DECELERATION || z->requested) {
            z->requested = 1;
            z->requestedInterval = p->packetThrottleInterval;
            z->requestedAcceleration = p->packetThrottleAcceleration;
            z->requestedDeceleration = p->packetThrottleDeceleration;
        }
        p->packetThrottleDeceleration = 0;
    }
    if (p->packetThrottle < z->lowestThrottle) z->lowestThrottle = p->packetThrottle;
    p->packetThrottleLimit = ENET_PEER_PACKET_THROTTLE_SCALE;
    p->packetThrottle = ENET_PEER_PACKET_THROTTLE_SCALE;
}

API int zeus_init(void) { return enet_initialize(); }
API void *zeus_open(const char *bind_ip, uint16_t port, int outgoing_prefix, int incoming_prefix) {
    ENetAddress address;
    ZeusHost *z = (ZeusHost *)calloc(1, sizeof(ZeusHost));
    if (!z) return NULL;
    z->lowestThrottle = ENET_PEER_PACKET_THROTTLE_SCALE;
    address.port = port;
    if (enet_address_set_host_ip(&address, bind_ip) != 0) { free(z); return NULL; }
    /* A redirect may reconnect before the retiring client closes its socket.
       Spare handshake slots prevent that old connection from blocking login. */
    z->host = enet_host_create(&address, incoming_prefix == 2 ? 8 : 1, 2, 0, 0);
    if (!z->host) { free(z); return NULL; }
    z->host->maximumPacketSize = 4 * 1024 * 1024;
    z->host->maximumWaitingData = 8 * 1024 * 1024;
    z->host->zeusOutgoingPrefix = outgoing_prefix != 0;
    z->host->zeusIncomingPrefix = incoming_prefix;
    z->host->checksum = enet_crc32;
    if (enet_host_compress_with_range_coder(z->host) != 0) {
        enet_host_destroy(z->host); free(z); return NULL;
    }
    return z;
}
API int zeus_connect(ZeusHost *z, const char *ip, uint16_t port) {
    ENetAddress address;
    address.port = port;
    if (!z || z->peer || enet_address_set_host_ip(&address, ip) != 0) return -1;
    z->peer = enet_host_connect(z->host, &address, 2, 0);
    if (!z->peer) return -1;
    enet_peer_timeout(z->peer, ZEUS_TIMEOUT_LIMIT, ZEUS_TIMEOUT_MIN, ZEUS_TIMEOUT_MAX);
    return 0;
}
/* Copy event payload before destroying the ENet packet. No native pointers escape. */
API int zeus_poll(ZeusHost *z, unsigned char *buffer, int capacity,
    int *type, int *length, int *channel, int *flags) {
    ENetEvent event;
    if (!z || !buffer || capacity < 0) return -1;
    int result;
    for (int skipped = 0; ; ++skipped) {
        zeus_keep_flowing(z);
        result = enet_host_service(z->host, &event, 0);
        zeus_keep_flowing(z);
        if (result <= 0) return result;
        if (event.type == ENET_EVENT_TYPE_CONNECT) {
            /* A single local client is supported: the new CONNECT proves every
               previously established connection is retiring (redirect, cancelled
               attempt, client restart). Release them all so stale peers can
               never exhaust handshake slots. Pending handshakes are kept. */
            for (ENetPeer *p = z->host->peers; p < &z->host->peers[z->host->peerCount]; ++p) {
                if (p == event.peer) continue;
                if (p->state == ENET_PEER_STATE_CONNECTED || p->state == ENET_PEER_STATE_DISCONNECT_LATER ||
                    p->state == ENET_PEER_STATE_DISCONNECTING || p->state == ENET_PEER_STATE_ACKNOWLEDGING_DISCONNECT ||
                    p->state == ENET_PEER_STATE_ZOMBIE) {
                    enet_peer_reset_queues(p);
                    enet_peer_reset(p);
                }
            }
            z->peer = event.peer;
            break;
        }
        if (event.peer == z->peer) break;
        if (event.type == ENET_EVENT_TYPE_RECEIVE) enet_packet_destroy(event.packet);
        if (skipped >= 63) return 0;
    }
    *type = event.type; *length = 0; *channel = event.channelID; *flags = 0;
    if (event.type == ENET_EVENT_TYPE_CONNECT) {
        enet_peer_timeout(z->peer, ZEUS_TIMEOUT_LIMIT, ZEUS_TIMEOUT_MIN, ZEUS_TIMEOUT_MAX);
    } else if (event.type == ENET_EVENT_TYPE_DISCONNECT) z->peer = NULL;
    else if (event.type == ENET_EVENT_TYPE_RECEIVE) {
        if (event.packet->dataLength > (size_t)capacity) {
            enet_packet_destroy(event.packet); return -2;
        }
        *length = (int)event.packet->dataLength;
        *flags = event.packet->flags & (ENET_PACKET_FLAG_RELIABLE |
            ENET_PACKET_FLAG_UNSEQUENCED | ENET_PACKET_FLAG_UNRELIABLE_FRAGMENT);
        memcpy(buffer, event.packet->data, event.packet->dataLength);
        enet_packet_destroy(event.packet);
    }
    return 1;
}
API int zeus_send(ZeusHost *z, const void *data, int length, int channel, int flags) {
    if (!z || !z->peer || length < 0 || length > 4*1024*1024 || channel < 0 || channel > 1) return -1;
    ENetPacket *packet = enet_packet_create(data, length, flags & 11);
    if (!packet) return -1;
    if (enet_peer_send(z->peer, (enet_uint8)channel, packet) != 0) {
        enet_packet_destroy(packet); return -1;
    }
    return 0;
}
/* Sleeps until a datagram arrives on either host's socket, or timeout_ms passes (ENet's own timers:
   resends, pings). The relay wakes the moment a packet comes in instead of on a fixed tick. */
API int zeus_wait(ZeusHost *a, ZeusHost *b, unsigned int timeout_ms) {
    ENetSocketSet set;
    ENetSocket highest = 0;
    ENET_SOCKETSET_EMPTY(set);
    if (a) { ENET_SOCKETSET_ADD(set, a->host->socket); highest = a->host->socket; }
    if (b) { ENET_SOCKETSET_ADD(set, b->host->socket); if (b->host->socket > highest) highest = b->host->socket; }
    if (!a && !b) return 0;
    return enet_socketset_select(highest, &set, NULL, timeout_ms);
}
API void zeus_flush(ZeusHost *z) { if(z) { zeus_keep_flowing(z); enet_host_flush(z->host); } }
/* Starts a fresh link's round-trip estimate at a known value instead of ENet's 500 ms guess: the game
   switches servers several times at login and on every world change, and each new link would otherwise
   show (and time its resends by) a far too high ping for its first seconds. */
API void zeus_seed_rtt(ZeusHost *z, unsigned int rtt) {
    ENetPeer *p;
    if (!z || !(p = z->peer) || rtt == 0) return;
    p->roundTripTime = p->lastRoundTripTime = p->lowestRoundTripTime = rtt;
    p->roundTripTimeVariance = p->lastRoundTripTimeVariance = p->highestRoundTripTimeVariance = rtt / 16 + 1;
}
/* The throttle settings the other side asked for; 0 when it asked for none. */
API int zeus_requested_throttle(ZeusHost *z, unsigned int *interval, unsigned int *acceleration, unsigned int *deceleration) {
    if (!z || !z->requested) return 0;
    *interval = z->requestedInterval; *acceleration = z->requestedAcceleration; *deceleration = z->requestedDeceleration;
    return 1;
}
/* Passes throttle settings on to the other side (the game's request, forwarded to its server). */
API void zeus_configure_throttle(ZeusHost *z, unsigned int interval, unsigned int acceleration, unsigned int deceleration) {
    if (!z || !z->peer || z->peer->state != ENET_PEER_STATE_CONNECTED) return;
    enet_peer_throttle_configure(z->peer, interval, acceleration, deceleration);
    zeus_keep_flowing(z);
    z->requested = 0; /* that was our own request, not the other side's */
}
/* Link quality for the diagnostic log: round trip, its variance and the lowest throttle ENet wanted
   since the last call (below 32 = a direct-path ENet would have dropped packets). */
API void zeus_link_stats(ZeusHost *z, unsigned int *rtt, unsigned int *variance, unsigned int *lowest) {
    *rtt = *variance = 0; *lowest = ENET_PEER_PACKET_THROTTLE_SCALE;
    if (!z || !z->peer) return;
    *rtt = z->peer->roundTripTime; *variance = z->peer->roundTripTimeVariance; *lowest = z->lowestThrottle;
    z->lowestThrottle = ENET_PEER_PACKET_THROTTLE_SCALE;
}
API void zeus_reset(ZeusHost *z) {
    if (z && z->peer) { enet_peer_disconnect_now(z->peer, 0); z->peer = NULL; }
}
API unsigned int zeus_rtt(ZeusHost *z) { return z && z->peer ? z->peer->roundTripTime : 0; }
API int zeus_connected(ZeusHost *z) { return z && z->peer && z->peer->state == ENET_PEER_STATE_CONNECTED; }
API uint16_t zeus_port(ZeusHost *z) { return z ? z->host->address.port : 0; }
API unsigned int zeus_received_datagrams(ZeusHost *z) { return z ? z->host->totalReceivedPackets : 0; }
API void zeus_checksum(ZeusHost *z, int enabled) { if(z) z->host->checksum = enabled ? enet_crc32 : NULL; }
API int zeus_receive_format(ZeusHost *z) { return z && z->host->zeusDetectedPrefix >= 0 ? (z->host->zeusDetectedPrefix + 1) * 10 + (z->host->checksum != NULL) : 0; }
API void zeus_close(ZeusHost *z) {
    if (z) { zeus_reset(z); enet_host_destroy(z->host); free(z); }
}

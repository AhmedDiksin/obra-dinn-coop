/*
 * Test-only stand-in for steam_api_coop.dll: two local game copies act as two Steam users.
 *
 * One PC can only be signed in to one Steam account, so tools/run_steam_qa.py swaps this DLL into the test
 * instances. It has the same flat exports the mod binds and talks over localhost UDP. It copies the Steam
 * behaviour the mod depends on:
 *   - LobbyCreated arrives twice (call result and broadcast), LobbyEnter likewise;
 *   - messages from a stranger raise a session request and are held until AcceptSessionWithUser;
 *   - unreliable messages over 1200 bytes fail, and may be lost (--mock-steam-loss=<percent>);
 *   - callback structs and SteamNetworkingMessage_t use the real 32-bit layouts (sender identity at 12).
 *
 * Game arguments: --mock-steam-user=<1..4> [--mock-steam-loss=<percent>]
 */
#include <winsock2.h>
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define API __declspec(dllexport)
#define BASE_PORT 47900
#define ACCOUNT_BASE 0x0110000100000000ull
#define LOBBY_BASE 0x0186000000000000ull
#define ACCOUNT_OFFSET 900000000u
#define FOREIGN_LOBBY (LOBBY_BASE | 0xFE)                /* another Spacewar game: joinable, but without our tag */
#define MAX_USERS 4
#define MAX_DATA 8

typedef struct { uint32_t type; int32_t size; uint64_t id; uint8_t pad[120]; } Identity; /* 136 bytes */
#pragma pack(push, 1)
typedef struct { void *data; int32_t size; uint32_t conn; Identity peer; uint8_t rest[64]; } Message;
typedef struct { char kind; uint32_t from; uint64_t lobby; uint32_t arg; } Header;
#pragma pack(pop)
typedef struct { int32_t user, callback; uint8_t *param; int32_t size; } CallbackMsg;
typedef struct Event { struct Event *next; int callback; int is_call; int size; uint8_t data[300]; } Event;
typedef struct Held { struct Held *next; uint32_t from; int size; uint8_t data[1400]; } Held;

static SOCKET g_sock = INVALID_SOCKET;
static int g_user = 1, g_loss = 0, g_serial = 0;
static uint64_t g_lobby, g_joining;                      /* lobby we are in / are asking to join */
static uint32_t g_members[MAX_USERS]; static int g_member_count, g_max_members;
static char g_keys[MAX_DATA][64], g_values[MAX_DATA][64]; static int g_data_count;
static uint64_t g_friend_lobby[MAX_USERS + 1];
static int g_accepted[MAX_USERS + 1], g_requested[MAX_USERS + 1];
static Event *g_events, *g_current; static uint8_t g_call[16];
static Held *g_inbox;

static uint64_t steam_id(int user) { return ACCOUNT_BASE | (ACCOUNT_OFFSET + user); }
static int user_of(uint64_t id) { int u = (int)((uint32_t)id - ACCOUNT_OFFSET); return u >= 1 && u <= MAX_USERS ? u : 0; }
static int lobby_owner(uint64_t lobby) { return (int)(lobby & 0xFF); }

static int arg_int(const char *name, int fallback) {
    const char *p = strstr(GetCommandLineA(), name);
    return p ? atoi(p + strlen(name)) : fallback;
}

static void post(int callback, int is_call, const void *data, int size) {
    Event *e = calloc(1, sizeof *e), **tail = &g_events;
    e->callback = callback; e->is_call = is_call; e->size = size; memcpy(e->data, data, size);
    while (*tail) tail = &(*tail)->next;
    *tail = e;
}

static void send_raw(int user, const void *data, int size) {
    struct sockaddr_in to = {0};
    to.sin_family = AF_INET; to.sin_port = htons((u_short)(BASE_PORT + user)); to.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    if (user && user != g_user) sendto(g_sock, data, size, 0, (struct sockaddr *)&to, sizeof to);
}

static void send_cmd(int user, char kind, uint64_t lobby, uint32_t arg, const void *body, int size) {
    uint8_t buf[2048]; Header h = { kind, (uint32_t)g_user, lobby, arg };
    memcpy(buf, &h, sizeof h); if (size) memcpy(buf + sizeof h, body, size);
    send_raw(user, buf, (int)sizeof h + size);
}

static void post_enter(uint64_t lobby, uint32_t response) {
    uint8_t d[20] = {0}; memcpy(d, &lobby, 8); memcpy(d + 16, &response, 4); post(504, 1, d, sizeof d);
}
static void post_chat(uint32_t user, uint32_t flags) {
    uint8_t d[32] = {0}; uint64_t id = steam_id(user);
    memcpy(d, &g_lobby, 8); memcpy(d + 8, &id, 8); memcpy(d + 16, &id, 8); memcpy(d + 24, &flags, 4); post(506, 0, d, sizeof d);
}
static void remove_member(uint32_t user) {
    for (int i = 0; i < g_member_count; i++) if (g_members[i] == user) {
        g_members[i] = g_members[--g_member_count]; post_chat(user, 2); return;
    }
}
static void set_data(const char *key, const char *value) {
    int i = 0; while (i < g_data_count && strcmp(g_keys[i], key)) i++;
    if (i == MAX_DATA) return;
    if (i == g_data_count) g_data_count++;
    snprintf(g_keys[i], 64, "%s", key); snprintf(g_values[i], 64, "%s", value);
}

static void handle(uint8_t *buf, int size) {
    Header h; if (size < (int)sizeof h) return;
    memcpy(&h, buf, sizeof h); uint8_t *body = buf + sizeof h; int len = size - (int)sizeof h;
    if (h.from < 1 || h.from > MAX_USERS) return;
    switch (h.kind) {
    case 'J': /* join request, answered by the owner: 'j' with ESteam enter response + lobby data */
        if (h.lobby != g_lobby || lobby_owner(g_lobby) != g_user) { send_cmd(h.from, 'j', h.lobby, 2, 0, 0); break; }
        if (g_member_count >= g_max_members) { send_cmd(h.from, 'j', h.lobby, 4, 0, 0); break; }
        g_members[g_member_count++] = h.from; post_chat(h.from, 1);
        { uint8_t d[sizeof g_keys + sizeof g_values]; memcpy(d, g_keys, sizeof g_keys); memcpy(d + sizeof g_keys, g_values, sizeof g_values);
          send_cmd(h.from, 'j', h.lobby, 1, d, sizeof d); }
        break;
    case 'j':
        if (h.lobby != g_joining) break;
        g_joining = 0;
        if (h.arg == 1 && len == sizeof g_keys + sizeof g_values) {
            memcpy(g_keys, body, sizeof g_keys); memcpy(g_values, body + sizeof g_keys, sizeof g_values); g_data_count = MAX_DATA;
            g_lobby = h.lobby; g_members[0] = lobby_owner(h.lobby); g_members[1] = g_user; g_member_count = 2;
        }
        post_enter(h.lobby, h.arg);
        break;
    case 'L': if (h.lobby == g_lobby) remove_member(h.from); break;
    case 'I': { uint8_t d[24] = {0}; uint64_t id = steam_id(h.from), game = 480;
        memcpy(d, &id, 8); memcpy(d + 8, &h.lobby, 8); memcpy(d + 16, &game, 8); post(503, 0, d, sizeof d); break; }
    case 'Q': send_cmd(h.from, 'S', g_lobby, 0, 0, 0); break;
    case 'S': g_friend_lobby[h.from] = h.lobby; break;
    case 'M': {
        Held *m = calloc(1, sizeof *m), **tail = &g_inbox;
        if (len > (int)sizeof m->data) { free(m); break; }
        m->from = h.from; m->size = len; memcpy(m->data, body, len);
        while (*tail) tail = &(*tail)->next;
        *tail = m;
        if (!g_accepted[h.from] && !g_requested[h.from]) {
            Identity id = { 16, 8, steam_id(h.from) }; g_requested[h.from] = 1; post(1251, 0, &id, sizeof id);
        }
        break; }
    }
}

static void pump(void) {
    uint8_t buf[2048]; int n;
    while (g_sock != INVALID_SOCKET && (n = recv(g_sock, (char *)buf, sizeof buf, 0)) != SOCKET_ERROR) handle(buf, n);
}

/* ---- init and callbacks ---- */
API char SteamAPI_IsSteamRunning(void) { return 1; }
API int SteamAPI_InitFlat(char *err) {
    WSADATA w; u_long nonblock = 1; struct sockaddr_in a = {0};
    WSAStartup(MAKEWORD(2, 2), &w);
    g_user = arg_int("--mock-steam-user=", 1); g_loss = arg_int("--mock-steam-loss=", 0); srand(1234 + g_user);
    g_sock = socket(AF_INET, SOCK_DGRAM, 0);
    a.sin_family = AF_INET; a.sin_port = htons((u_short)(BASE_PORT + g_user)); a.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    if (bind(g_sock, (struct sockaddr *)&a, sizeof a)) { strcpy(err, "mock port in use"); return 1; }
    ioctlsocket(g_sock, FIONBIO, &nonblock);
    return 0;
}
API void SteamAPI_ISteamMatchmaking_LeaveLobby(void *s, uint64_t lobby) {
    if (lobby != g_lobby || !lobby) return;
    for (int i = 0; i < g_member_count; i++) send_cmd(g_members[i], 'L', lobby, 0, 0, 0);
    g_lobby = 0; g_member_count = 0; g_data_count = 0; memset(g_keys, 0, sizeof g_keys); memset(g_values, 0, sizeof g_values);
}
API void SteamAPI_Shutdown(void) { SteamAPI_ISteamMatchmaking_LeaveLobby(0, g_lobby); closesocket(g_sock); g_sock = INVALID_SOCKET; }
API int SteamAPI_GetHSteamPipe(void) { return 1; }
API void SteamAPI_ManualDispatch_Init(void) {}
API void SteamAPI_ManualDispatch_RunFrame(int pipe) { pump(); }
API char SteamAPI_ManualDispatch_GetNextCallback(int pipe, CallbackMsg *msg) {
    if (!g_events) return 0;
    g_current = g_events; g_events = g_events->next;
    msg->user = 1; msg->callback = g_current->callback; msg->param = g_current->data; msg->size = g_current->size;
    if (g_current->is_call) { /* first delivery is the call result, then the same event again as a broadcast */
        uint64_t call = (uint64_t)++g_serial;
        memcpy(g_call, &call, 8); memcpy(g_call + 8, &g_current->callback, 4); memcpy(g_call + 12, &g_current->size, 4);
        msg->callback = 703; msg->param = g_call; msg->size = sizeof g_call;
    }
    return 1;
}
API void SteamAPI_ManualDispatch_FreeLastCallback(int pipe) {
    if (g_current && g_current->is_call) { g_current->is_call = 0; g_current->next = g_events; g_events = g_current; }
    else free(g_current);
    g_current = 0;
}
API char SteamAPI_ManualDispatch_GetAPICallResult(int pipe, uint64_t call, void *out, int size, int callback, char *failed) {
    *failed = 0;
    if (!g_current || !g_current->is_call || callback != g_current->callback || size != g_current->size) { *failed = 1; return 0; }
    memcpy(out, g_current->data, size); return 1;
}
API void *SteamAPI_SteamUser_v023(void) { return &g_user; }
API void *SteamAPI_SteamFriends_v018(void) { return &g_user; }
API void *SteamAPI_SteamMatchmaking_v009(void) { return &g_user; }
API void *SteamAPI_SteamUtils_v010(void) { return &g_user; }
API void *SteamAPI_SteamNetworkingMessages_SteamAPI_v002(void) { return &g_user; }
API void *SteamAPI_SteamNetworkingUtils_SteamAPI_v004(void) { return &g_user; }

/* ---- utils, user, friends (users 1 and 2 are friends with everyone) ---- */
API uint32_t SteamAPI_ISteamUtils_GetAppID(void *s) { return 480; }
API char SteamAPI_ISteamUtils_IsOverlayEnabled(void *s) { return 0; }
API char SteamAPI_ISteamUser_BLoggedOn(void *s) { return 1; }
API uint64_t SteamAPI_ISteamUser_GetSteamID(void *s) { return steam_id(g_user); }
static const char *name_of(int user) { static const char *n[] = { "?", "Mock One", "Mock Tw\xc3\xb3", "Mock Three", "Mock Four" }; return n[user]; }
API const char *SteamAPI_ISteamFriends_GetPersonaName(void *s) { return name_of(g_user); }
API int SteamAPI_ISteamFriends_GetFriendCount(void *s, int flags) { return MAX_USERS - 1; }
API uint64_t SteamAPI_ISteamFriends_GetFriendByIndex(void *s, int i, int flags) { return steam_id(i + 1 >= g_user ? i + 2 : i + 1); }
API const char *SteamAPI_ISteamFriends_GetFriendPersonaName(void *s, uint64_t id) { return name_of(user_of(id)); }
API int SteamAPI_ISteamFriends_GetFriendPersonaState(void *s, uint64_t id) { return 1; }
API char SteamAPI_ISteamFriends_GetFriendGamePlayed(void *s, uint64_t id, uint8_t *info) {
    uint64_t game = 480; int u = user_of(id);
    send_cmd(u, 'Q', 0, 0, 0, 0);
    memset(info, 0, 24); memcpy(info, &game, 8); memcpy(info + 16, &g_friend_lobby[u], 8); return 1;
}
API char SteamAPI_ISteamFriends_SetRichPresence(void *s, const char *k, const char *v) { return 1; }
API void SteamAPI_ISteamFriends_ClearRichPresence(void *s) {}
API void SteamAPI_ISteamFriends_ActivateGameOverlayInviteDialog(void *s, uint64_t lobby) {}

/* ---- lobbies ---- */
API uint64_t SteamAPI_ISteamMatchmaking_CreateLobby(void *s, int type, int max_members) {
    uint8_t d[16] = {0}; int32_t ok = 1;
    g_lobby = LOBBY_BASE | ((uint64_t)(GetTickCount() & 0xFFFFFF) << 8) | (uint64_t)g_user;
    g_members[0] = g_user; g_member_count = 1; g_max_members = max_members; g_data_count = 0;
    memcpy(d, &ok, 4); memcpy(d + 8, &g_lobby, 8); post(513, 1, d, sizeof d); post_enter(g_lobby, 1);
    return 1;
}
API uint64_t SteamAPI_ISteamMatchmaking_JoinLobby(void *s, uint64_t lobby) {
    if (lobby == FOREIGN_LOBBY) { g_lobby = lobby; g_member_count = 0; g_data_count = 0; post_enter(lobby, 1); return 1; }
    g_joining = lobby; send_cmd(lobby_owner(lobby), 'J', lobby, 0, 0, 0); return 1;
}
API char SteamAPI_ISteamMatchmaking_InviteUserToLobby(void *s, uint64_t lobby, uint64_t user) { send_cmd(user_of(user), 'I', lobby, 0, 0, 0); return 1; }
API int SteamAPI_ISteamMatchmaking_GetNumLobbyMembers(void *s, uint64_t lobby) { return lobby == g_lobby ? g_member_count : 0; }
API uint64_t SteamAPI_ISteamMatchmaking_GetLobbyMemberByIndex(void *s, uint64_t lobby, int i) { return steam_id(g_members[i]); }
API uint64_t SteamAPI_ISteamMatchmaking_GetLobbyOwner(void *s, uint64_t lobby) { return lobby == g_lobby ? steam_id(lobby_owner(lobby)) : 0; }
API char SteamAPI_ISteamMatchmaking_SetLobbyData(void *s, uint64_t lobby, const char *k, const char *v) { set_data(k, v); return 1; }
API const char *SteamAPI_ISteamMatchmaking_GetLobbyData(void *s, uint64_t lobby, const char *k) {
    if (lobby != g_lobby) return "1"; /* simplification: every lobby seen from outside is tagged */
    for (int i = 0; i < g_data_count; i++) if (!strcmp(g_keys[i], k)) return g_values[i];
    return "";
}
API char SteamAPI_ISteamMatchmaking_RequestLobbyData(void *s, uint64_t lobby) {
    uint8_t d[20] = {0}; memcpy(d, &lobby, 8); memcpy(d + 8, &lobby, 8); d[16] = 1; post(505, 0, d, sizeof d); return 1;
}

/* ---- messages ---- */
API void SteamAPI_ISteamNetworkingUtils_InitRelayNetworkAccess(void *s) {}
API void SteamAPI_SteamNetworkingIdentity_SetSteamID64(Identity *i, uint64_t id) { i->type = 16; i->size = 8; i->id = id; }
API uint64_t SteamAPI_SteamNetworkingIdentity_GetSteamID64(Identity *i) { return i->type == 16 ? i->id : 0; }
API int SteamAPI_ISteamNetworkingMessages_SendMessageToUser(void *s, Identity *to, const void *data, uint32_t size, int flags, int channel) {
    int u = user_of(to->id);
    if (size > 1200) return 8; /* k_EResultInvalidParam */
    g_accepted[u] = 1;         /* sending to someone accepts their session */
    if (rand() % 100 >= g_loss) send_cmd(u, 'M', 0, 0, data, (int)size);
    return 1;
}
API char SteamAPI_ISteamNetworkingMessages_AcceptSessionWithUser(void *s, Identity *id) { int u = user_of(id->id); g_accepted[u] = 1; g_requested[u] = 0; return 1; }
API int SteamAPI_ISteamNetworkingMessages_ReceiveMessagesOnChannel(void *s, int channel, Message **out, int max) {
    int n = 0; Held **p = &g_inbox;
    pump();
    while (*p && n < max) {
        Held *h = *p;
        if (!g_accepted[h->from]) { p = &h->next; continue; }
        Message *m = calloc(1, sizeof *m + h->size);
        m->data = m + 1; m->size = h->size; memcpy(m->data, h->data, h->size);
        SteamAPI_SteamNetworkingIdentity_SetSteamID64(&m->peer, steam_id(h->from));
        out[n++] = m; *p = h->next; free(h);
    }
    return n;
}
API void SteamAPI_SteamNetworkingMessage_t_Release(Message *m) { free(m); }

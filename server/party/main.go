// Vexel's party server: tells friends who's online and passes encrypted messages between them. It keeps nothing: no
// database, no files, no log of who connected. Everything is in memory and gone when someone disconnects.
//
// Who you are is a key on your own device; your friend code is a hash of it. You're only visible to people you've
// allowed who've allowed you too, and only they can message you. Messages are encrypted between devices: the server sees
// their size and who they're between, and can't read them.
package main

import (
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base32"
	"encoding/json"
	"log"
	"math/big"
	"net"
	"net/http"
	"os"
	"os/signal"
	"strings"
	"sync"
	"syscall"
	"time"

	"github.com/coder/websocket"
)

const (
	maxMessage   = 16 << 10
	maxAllowed   = 500
	maxConns     = 5000
	maxPerIP     = 20
	authTimeout  = 10 * time.Second
	pingEvery    = 30 * time.Second
	sendQueue    = 128
	msgsPerSec   = 20
	msgBurst     = 80
	reqsPerHour  = 10
	authPurpose  = "vexel-party-auth:v1"
	dhKeyPurpose = "vexel-party-dh:v1"
)

var codes = base32.NewEncoding("0123456789ABCDEFGHJKMNPQRSTVWXYZ").WithPadding(base32.NoPadding)

// frame is every message, both ways.
type frame struct {
	T     string   `json:"t"`
	Nonce []byte   `json:"nonce,omitempty"`
	Key   []byte   `json:"key,omitempty"`
	DH    []byte   `json:"dh,omitempty"`
	DHSig []byte   `json:"dhSig,omitempty"`
	Sig   []byte   `json:"sig,omitempty"`
	IDs   []string `json:"ids,omitempty"`
	ID    string   `json:"id,omitempty"`
	To    string   `json:"to,omitempty"`
	From  string   `json:"from,omitempty"`
	Data  []byte   `json:"data,omitempty"`
}

type client struct {
	id             string
	key, dh, dhSig []byte
	allow          map[string]bool // hub.mu
	out            chan frame
	kick           context.CancelFunc
}

type hub struct {
	mu    sync.Mutex
	on    map[string]*client
	perIP map[string]int
	total int
	reqs  map[string][]time.Time // friend requests per address, for the last hour
	trust bool                   // behind a reverse proxy: the address is in X-Forwarded-For
	host  string                 // the public name, when the proxy doesn't pass it on
}

func newHub(trust bool, host string) *hub {
	return &hub{on: map[string]*client{}, perIP: map[string]int{}, reqs: map[string][]time.Time{}, trust: trust, host: host}
}

func idOf(key []byte) string { h := sha256.Sum256(key); return codes.EncodeToString(h[:15]) }

func verify(key []byte, purpose string, msg, sig []byte) bool {
	if len(key) != 65 || len(sig) != 64 {
		return false
	}
	x, y := elliptic.Unmarshal(elliptic.P256(), key)
	if x == nil {
		return false
	}
	h := sha256.Sum256(append([]byte(purpose+"|"), msg...))
	return ecdsa.Verify(&ecdsa.PublicKey{Curve: elliptic.P256(), X: x, Y: y}, h[:], new(big.Int).SetBytes(sig[:32]), new(big.Int).SetBytes(sig[32:]))
}

// send queues a frame; a client too slow to take it is dropped.
func (c *client) send(f frame) {
	select {
	case c.out <- f:
	default:
		c.kick()
	}
}

func mutual(a, b *client) bool { return a.allow[b.id] && b.allow[a.id] }
func present(c *client) frame  { return frame{T: "on", ID: c.id, Key: c.key, DH: c.dh, DHSig: c.dhSig} }

// setAllow changes who c is visible to, telling both sides what that shows or hides.
func (h *hub) setAllow(c *client, ids []string) {
	h.mu.Lock()
	defer h.mu.Unlock()
	if h.on[c.id] != c {
		return
	}
	old := c.allow
	c.allow = make(map[string]bool, len(ids))
	for _, id := range ids {
		if id != c.id {
			c.allow[id] = true
		}
	}
	touched := map[string]bool{}
	for id := range old {
		touched[id] = true
	}
	for id := range c.allow {
		touched[id] = true
	}
	for id := range touched {
		p := h.on[id]
		if p == nil || !p.allow[c.id] {
			continue
		}
		was, is := old[id], c.allow[id]
		if is && !was {
			p.send(present(c))
			c.send(present(p))
		} else if was && !is {
			p.send(frame{T: "off", ID: c.id})
			c.send(frame{T: "off", ID: p.id})
		}
	}
}

func (h *hub) join(c *client) {
	h.mu.Lock()
	old := h.on[c.id]
	if old != nil {
		h.hide(old)
	}
	h.on[c.id] = c
	h.mu.Unlock()
	if old != nil {
		old.kick() // the same person from a newer connection
	}
}

// hide tells everyone who can see c that it's gone. mu held.
func (h *hub) hide(c *client) {
	for id := range c.allow {
		if p := h.on[id]; p != nil && p.allow[c.id] {
			p.send(frame{T: "off", ID: c.id})
		}
	}
}

func (h *hub) leave(c *client) {
	h.mu.Lock()
	defer h.mu.Unlock()
	if h.on[c.id] == c {
		h.hide(c)
		delete(h.on, c.id)
	}
}

func (h *hub) relay(from *client, f frame) {
	h.mu.Lock()
	defer h.mu.Unlock()
	if p := h.on[f.To]; p != nil && mutual(from, p) {
		p.send(frame{T: "msg", From: from.id, Data: f.Data})
	}
}

// request passes on "someone with your code would like to be friends". The sender is never told whether they're there.
func (h *hub) request(from *client, ip, to string) {
	h.mu.Lock()
	defer h.mu.Unlock()
	now := time.Now()
	keep := h.reqs[ip][:0]
	for _, t := range h.reqs[ip] {
		if now.Sub(t) < time.Hour {
			keep = append(keep, t)
		}
	}
	if len(keep) >= reqsPerHour {
		h.reqs[ip] = keep
		return
	}
	h.reqs[ip] = append(keep, now)
	if p := h.on[to]; p != nil && p != from {
		p.send(frame{T: "req", From: from.id})
	}
}

func (h *hub) sweep() {
	h.mu.Lock()
	defer h.mu.Unlock()
	for ip, ts := range h.reqs {
		if len(ts) == 0 || time.Since(ts[len(ts)-1]) > time.Hour {
			delete(h.reqs, ip)
		}
	}
}

func (h *hub) address(r *http.Request) string {
	if h.trust {
		// The last one is what our own proxy saw; anything before it came from the client.
		if v := r.Header.Values("X-Forwarded-For"); len(v) > 0 {
			parts := strings.Split(v[len(v)-1], ",")
			return strings.TrimSpace(parts[len(parts)-1])
		}
	}
	ip, _, err := net.SplitHostPort(r.RemoteAddr)
	if err != nil {
		return r.RemoteAddr
	}
	return ip
}

func (h *hub) admit(ip string) bool {
	h.mu.Lock()
	defer h.mu.Unlock()
	if h.total >= maxConns || h.perIP[ip] >= maxPerIP {
		return false
	}
	h.total++
	h.perIP[ip]++
	return true
}

func (h *hub) release(ip string) {
	h.mu.Lock()
	defer h.mu.Unlock()
	h.total--
	if h.perIP[ip]--; h.perIP[ip] <= 0 {
		delete(h.perIP, ip)
	}
}

func (h *hub) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	ip := h.address(r)
	if !h.admit(ip) {
		http.Error(w, "busy", http.StatusServiceUnavailable)
		return
	}
	defer h.release(ip)
	ws, err := websocket.Accept(w, r, nil) // browsers on other sites are refused (Origin must match)
	if err != nil {
		return
	}
	defer ws.CloseNow()
	ws.SetReadLimit(maxMessage)
	ctx, cancel := context.WithCancel(r.Context())
	defer cancel()

	host := h.host
	if host == "" {
		host = strings.ToLower(r.Host)
	}
	nonce := make([]byte, 32)
	if _, err := rand.Read(nonce); err != nil {
		return
	}
	if write(ctx, ws, frame{T: "hello", Nonce: nonce}) != nil {
		return
	}
	actx, acancel := context.WithTimeout(ctx, authTimeout)
	a, err := read(actx, ws)
	acancel()
	// Signed for this server by name, so another server can't pass the challenge on and pose as someone.
	if err != nil || a.T != "auth" || len(a.DH) != 65 || !verify(a.Key, authPurpose, append([]byte(host+"|"), nonce...), a.Sig) || !verify(a.Key, dhKeyPurpose, a.DH, a.DHSig) {
		ws.Close(websocket.StatusPolicyViolation, "auth")
		return
	}
	c := &client{id: idOf(a.Key), key: a.Key, dh: a.DH, dhSig: a.DHSig, allow: map[string]bool{}, out: make(chan frame, sendQueue), kick: cancel}
	c.send(frame{T: "ok", ID: c.id})
	h.join(c)
	defer h.leave(c)

	go func() {
		defer cancel()
		tick := time.NewTicker(pingEvery)
		defer tick.Stop()
		for {
			select {
			case <-ctx.Done():
				return
			case f := <-c.out:
				if write(ctx, ws, f) != nil {
					return
				}
			case <-tick.C:
				pctx, pc := context.WithTimeout(ctx, 10*time.Second)
				err := ws.Ping(pctx)
				pc()
				if err != nil {
					return
				}
			}
		}
	}()

	tokens, last := float64(msgBurst), time.Now()
	for {
		f, err := read(ctx, ws)
		if err != nil {
			return
		}
		now := time.Now()
		if tokens += now.Sub(last).Seconds() * msgsPerSec; tokens > msgBurst {
			tokens = msgBurst
		}
		last = now
		if tokens--; tokens < 0 {
			ws.Close(websocket.StatusPolicyViolation, "too fast")
			return
		}
		switch f.T {
		case "allow":
			if len(f.IDs) <= maxAllowed {
				h.setAllow(c, f.IDs)
			}
		case "msg":
			h.relay(c, f)
		case "req":
			h.request(c, ip, f.To)
		}
	}
}

func read(ctx context.Context, ws *websocket.Conn) (frame, error) {
	var f frame
	_, b, err := ws.Read(ctx)
	if err == nil {
		err = json.Unmarshal(b, &f)
	}
	return f, err
}

func write(ctx context.Context, ws *websocket.Conn, f frame) error {
	b, err := json.Marshal(f)
	if err != nil {
		return err
	}
	wctx, cancel := context.WithTimeout(ctx, 10*time.Second)
	defer cancel()
	return ws.Write(wctx, websocket.MessageText, b)
}

func main() {
	addr := os.Getenv("LISTEN")
	if addr == "" {
		addr = ":8080"
	}
	h := newHub(os.Getenv("TRUST_PROXY") == "1", strings.ToLower(os.Getenv("PUBLIC_HOST")))
	mux := http.NewServeMux()
	mux.Handle("/party", h)
	mux.HandleFunc("/healthz", func(w http.ResponseWriter, _ *http.Request) { w.Write([]byte("ok")) })
	// Nothing about who connects is logged: net/http's own error log (which names addresses) is off too.
	srv := &http.Server{Addr: addr, Handler: mux, ReadHeaderTimeout: 10 * time.Second, MaxHeaderBytes: 16 << 10, ErrorLog: log.New(nowhere{}, "", 0)}
	go func() {
		for range time.Tick(10 * time.Minute) {
			h.sweep()
		}
	}()
	go func() {
		sig := make(chan os.Signal, 1)
		signal.Notify(sig, syscall.SIGINT, syscall.SIGTERM)
		<-sig
		ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
		defer cancel()
		srv.Shutdown(ctx)
	}()
	log.Printf("Vexel party server on %s", addr)
	if err := srv.ListenAndServe(); err != http.ErrServerClosed {
		log.Fatal(err)
	}
}

type nowhere struct{}

func (nowhere) Write(p []byte) (int, error) { return len(p), nil }

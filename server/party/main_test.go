package main

import (
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/sha256"
	"net/http/httptest"
	"strings"
	"testing"
	"time"

	"github.com/coder/websocket"
)

type person struct {
	t    *testing.T
	ws   *websocket.Conn
	k    *ecdsa.PrivateKey
	id   string
	host string
}

func sign(k *ecdsa.PrivateKey, purpose string, msg []byte) []byte {
	h := sha256.Sum256(append([]byte(purpose+"|"), msg...))
	r, s, _ := ecdsa.Sign(rand.Reader, k, h[:])
	b := make([]byte, 64)
	r.FillBytes(b[:32])
	s.FillBytes(b[32:])
	return b
}

func newKey() *ecdsa.PrivateKey { k, _ := ecdsa.GenerateKey(elliptic.P256(), rand.Reader); return k }

func dial(t *testing.T, s *httptest.Server, k *ecdsa.PrivateKey, host string) (*person, error) {
	ctx, c := context.WithTimeout(context.Background(), 5*time.Second)
	defer c()
	ws, _, err := websocket.Dial(ctx, "ws"+strings.TrimPrefix(s.URL, "http")+"/party", nil)
	if err != nil {
		t.Fatal(err)
	}
	p := &person{t: t, ws: ws, k: k}
	hello, err := read(ctx, ws)
	if err != nil {
		t.Fatal(err)
	}
	if host == "" {
		host = strings.TrimPrefix(s.URL, "http://")
	}
	pub := elliptic.Marshal(elliptic.P256(), k.X, k.Y)
	write(ctx, ws, frame{T: "auth", Key: pub, DH: pub, DHSig: sign(k, dhKeyPurpose, pub), Sig: sign(k, authPurpose, append([]byte(host+"|"), hello.Nonce...))})
	ok, err := read(ctx, ws)
	p.id = ok.ID
	return p, err
}

func (p *person) send(f frame) { write(context.Background(), p.ws, f) }
func (p *person) want(typ, id string) frame {
	p.t.Helper()
	ctx, c := context.WithTimeout(context.Background(), 3*time.Second)
	defer c()
	f, err := read(ctx, p.ws)
	if err != nil || f.T != typ || (f.ID+f.From) != id {
		p.t.Fatalf("wanted %s %s, got %+v %v", typ, id, f, err)
	}
	return f
}

func TestServer(t *testing.T) {
	s := httptest.NewServer(newHub(false, ""))
	defer s.Close()
	a, _ := dial(t, s, newKey(), "")
	b, _ := dial(t, s, newKey(), "")
	x, _ := dial(t, s, newKey(), "")
	if a.id != idOf(elliptic.Marshal(elliptic.P256(), a.k.X, a.k.Y)) || len(a.id) != 24 {
		t.Fatal("id", a.id)
	}
	// One side alone sees nothing and can't message; then a request; then both.
	a.send(frame{T: "allow", IDs: []string{b.id}})
	a.send(frame{T: "msg", To: b.id, Data: []byte("early")})
	a.send(frame{T: "req", To: b.id})
	b.want("req", a.id) // not the early message
	b.send(frame{T: "allow", IDs: []string{a.id}})
	if f := a.want("on", b.id); len(f.Key) != 65 {
		t.Fatal("no key")
	}
	b.want("on", a.id)
	a.send(frame{T: "msg", To: b.id, Data: []byte("hi")})
	if f := b.want("msg", a.id); string(f.Data) != "hi" {
		t.Fatal("data")
	}
	// A stranger allowing them learns nothing, and can't message.
	x.send(frame{T: "allow", IDs: []string{a.id, b.id}})
	x.send(frame{T: "msg", To: a.id, Data: []byte("spam")})
	// Unfriending hides both ways.
	b.send(frame{T: "allow"})
	a.want("off", b.id)
	b.want("off", a.id)
	b.send(frame{T: "allow", IDs: []string{a.id}})
	a.want("on", b.id)
	b.want("on", a.id)
	// The same person again replaces the first connection; leaving is seen.
	b2, _ := dial(t, s, b.k, "")
	a.want("off", b.id)
	b2.send(frame{T: "allow", IDs: []string{a.id}})
	a.want("on", b.id)
	b2.want("on", a.id)
	b2.ws.CloseNow()
	a.want("off", b.id)
}

func TestRefusesBadAuth(t *testing.T) {
	s := httptest.NewServer(newHub(false, ""))
	defer s.Close()
	if _, err := dial(t, s, newKey(), "another.example"); err == nil {
		t.Fatal("signed for another server: should be refused")
	}
}

func TestLimits(t *testing.T) {
	s := httptest.NewServer(newHub(false, ""))
	defer s.Close()
	a, _ := dial(t, s, newKey(), "")
	b, _ := dial(t, s, newKey(), "")
	for i := 0; i < reqsPerHour+5; i++ {
		a.send(frame{T: "req", To: b.id})
	}
	for i := 0; i < reqsPerHour; i++ {
		b.want("req", a.id)
	}
	ctx, c := context.WithTimeout(context.Background(), 300*time.Millisecond)
	defer c()
	if f, err := read(ctx, b.ws); err == nil {
		t.Fatal("over the limit", f)
	}
	for i := 0; i < msgBurst+60; i++ {
		a.send(frame{T: "msg", To: "NOBODY"})
	}
	ctx2, c2 := context.WithTimeout(context.Background(), 3*time.Second)
	defer c2()
	if _, err := read(ctx2, a.ws); err == nil {
		t.Fatal("flooding should disconnect")
	}
}

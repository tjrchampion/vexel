// SPDX-License-Identifier: AGPL-3.0-only WITH OpenSSL exception (see LICENSE)
//
// Just enough JSON for the control messages: one flat object of strings, numbers, booleans and null (nested
// values are skipped), and a writer.

#include "vexelps.h"

#include <ctype.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

typedef enum { JV_STR, JV_NUM, JV_BOOL, JV_OTHER } JvType;

typedef struct
{
	char *key;
	JvType type;
	char *str;
	double num;
	bool b;
} JvField;

struct VpsJson
{
	JvField *f;
	size_t n, cap;
};

typedef struct
{
	const char *p, *end;
} Cur;

static void ws(Cur *c)
{
	while(c->p < c->end && isspace((unsigned char)*c->p))
		c->p++;
}

static void put_utf8(char **o, unsigned cp)
{
	char *q = *o;
	if(cp < 0x80) *q++ = (char)cp;
	else if(cp < 0x800) { *q++ = (char)(0xC0 | (cp >> 6)); *q++ = (char)(0x80 | (cp & 0x3F)); }
	else { *q++ = (char)(0xE0 | (cp >> 12)); *q++ = (char)(0x80 | ((cp >> 6) & 0x3F)); *q++ = (char)(0x80 | (cp & 0x3F)); }
	*o = q;
}

static char *parse_string(Cur *c)
{
	if(c->p >= c->end || *c->p != '"')
		return NULL;
	c->p++;
	char *out = malloc((size_t)(c->end - c->p) + 1), *o = out;
	if(!out)
		return NULL;
	while(c->p < c->end && *c->p != '"')
	{
		char ch = *c->p++;
		if(ch != '\\') { *o++ = ch; continue; }
		if(c->p >= c->end) break;
		char e = *c->p++;
		switch(e)
		{
			case 'n': *o++ = '\n'; break;
			case 't': *o++ = '\t'; break;
			case 'r': *o++ = '\r'; break;
			case 'b': *o++ = '\b'; break;
			case 'f': *o++ = '\f'; break;
			case 'u':
			{
				unsigned cp = 0;
				for(int i = 0; i < 4 && c->p < c->end; i++)
				{
					char h = *c->p++;
					cp = cp * 16 + (unsigned)(isdigit((unsigned char)h) ? h - '0' : (tolower((unsigned char)h) - 'a' + 10));
				}
				put_utf8(&o, cp);
				break;
			}
			default: *o++ = e; break;
		}
	}
	if(c->p >= c->end) { free(out); return NULL; }
	c->p++;
	*o = 0;
	return out;
}

static bool skip_value(Cur *c)
{
	ws(c);
	if(c->p >= c->end) return false;
	if(*c->p == '"') { char *s = parse_string(c); free(s); return s != NULL; }
	if(*c->p == '{' || *c->p == '[')
	{
		int depth = 0;
		while(c->p < c->end)
		{
			if(*c->p == '"') { char *s = parse_string(c); if(!s) return false; free(s); continue; }
			if(*c->p == '{' || *c->p == '[') depth++;
			else if(*c->p == '}' || *c->p == ']') { depth--; if(depth == 0) { c->p++; return true; } }
			c->p++;
		}
		return false;
	}
	while(c->p < c->end && *c->p != ',' && *c->p != '}' && !isspace((unsigned char)*c->p))
		c->p++;
	return true;
}

VpsJson *vps_json_parse(const char *text, size_t len)
{
	Cur c = { text, text + len };
	VpsJson *j = calloc(1, sizeof(*j));
	if(!j) return NULL;
	ws(&c);
	if(c.p >= c.end || *c.p != '{') goto fail;
	c.p++;
	ws(&c);
	if(c.p < c.end && *c.p == '}') return j;
	while(c.p < c.end)
	{
		ws(&c);
		char *key = parse_string(&c);
		if(!key) goto fail;
		ws(&c);
		if(c.p >= c.end || *c.p != ':') { free(key); goto fail; }
		c.p++;
		ws(&c);
		if(j->n == j->cap)
		{
			j->cap = j->cap ? j->cap * 2 : 8;
			JvField *nf = realloc(j->f, j->cap * sizeof(JvField));
			if(!nf) { free(key); goto fail; }
			j->f = nf;
		}
		JvField *f = &j->f[j->n++];
		memset(f, 0, sizeof(*f));
		f->key = key;
		if(c.p < c.end && *c.p == '"') { f->type = JV_STR; f->str = parse_string(&c); if(!f->str) goto fail; }
		else if(c.end - c.p >= 4 && !strncmp(c.p, "true", 4)) { f->type = JV_BOOL; f->b = true; c.p += 4; }
		else if(c.end - c.p >= 5 && !strncmp(c.p, "false", 5)) { f->type = JV_BOOL; f->b = false; c.p += 5; }
		else if(c.p < c.end && (*c.p == '-' || isdigit((unsigned char)*c.p)))
		{
			char tmp[64];
			size_t k = 0;
			while(c.p < c.end && k < sizeof(tmp) - 1 && strchr("+-0123456789.eE", *c.p)) tmp[k++] = *c.p++;
			tmp[k] = 0;
			f->type = JV_NUM;
			f->num = strtod(tmp, NULL);
		}
		else { f->type = JV_OTHER; if(!skip_value(&c)) goto fail; }
		ws(&c);
		if(c.p < c.end && *c.p == ',') { c.p++; continue; }
		if(c.p < c.end && *c.p == '}') return j;
		goto fail;
	}
fail:
	vps_json_free(j);
	return NULL;
}

void vps_json_free(VpsJson *j)
{
	if(!j) return;
	for(size_t i = 0; i < j->n; i++) { free(j->f[i].key); free(j->f[i].str); }
	free(j->f);
	free(j);
}

static const JvField *find(const VpsJson *j, const char *key)
{
	for(size_t i = 0; j && i < j->n; i++)
		if(!strcmp(j->f[i].key, key))
			return &j->f[i];
	return NULL;
}

const char *vps_json_str(const VpsJson *j, const char *key)
{
	const JvField *f = find(j, key);
	return f && f->type == JV_STR ? f->str : NULL;
}

double vps_json_num(const VpsJson *j, const char *key, double dflt)
{
	const JvField *f = find(j, key);
	return f && f->type == JV_NUM ? f->num : dflt;
}

bool vps_json_bool(const VpsJson *j, const char *key, bool dflt)
{
	const JvField *f = find(j, key);
	return f && f->type == JV_BOOL ? f->b : dflt;
}

// ---- writer ------------------------------------------------------------------------------------------------

static void put(VpsJw *w, const char *s, size_t n)
{
	if(w->len + n + 1 > w->cap)
	{
		size_t cap = w->cap ? w->cap : 256;
		while(cap < w->len + n + 1) cap *= 2;
		char *nb = realloc(w->buf, cap);
		if(!nb) return;
		w->buf = nb;
		w->cap = cap;
	}
	memcpy(w->buf + w->len, s, n);
	w->len += n;
	w->buf[w->len] = 0;
}

static void puts_(VpsJw *w, const char *s) { put(w, s, strlen(s)); }

static void quoted(VpsJw *w, const char *s)
{
	put(w, "\"", 1);
	for(const unsigned char *p = (const unsigned char *)(s ? s : ""); *p; p++)
	{
		char esc[8];
		if(*p == '"' || *p == '\\') { esc[0] = '\\'; esc[1] = (char)*p; put(w, esc, 2); }
		else if(*p < 0x20) { snprintf(esc, sizeof(esc), "\\u%04x", *p); puts_(w, esc); }
		else put(w, (const char *)p, 1);
	}
	put(w, "\"", 1);
}

static void key(VpsJw *w, const char *k)
{
	if(!w->first) put(w, ",", 1);
	w->first = false;
	quoted(w, k);
	put(w, ":", 1);
}

void vps_jw_begin(VpsJw *w, const char *type)
{
	memset(w, 0, sizeof(*w));
	w->first = true;
	put(w, "{", 1);
	vps_jw_str(w, "type", type);
}

void vps_jw_str(VpsJw *w, const char *k, const char *v) { key(w, k); quoted(w, v); }

void vps_jw_num(VpsJw *w, const char *k, double v)
{
	char tmp[64];
	key(w, k);
	if(v == (double)(long long)v) snprintf(tmp, sizeof(tmp), "%lld", (long long)v);
	else snprintf(tmp, sizeof(tmp), "%.6g", v);
	puts_(w, tmp);
}

void vps_jw_bool(VpsJw *w, const char *k, bool v) { key(w, k); puts_(w, v ? "true" : "false"); }

void vps_jw_hex(VpsJw *w, const char *k, const uint8_t *b, size_t n)
{
	static const char hx[] = "0123456789abcdef";
	key(w, k);
	put(w, "\"", 1);
	for(size_t i = 0; i < n; i++) { char t[2] = { hx[b[i] >> 4], hx[b[i] & 15] }; put(w, t, 2); }
	put(w, "\"", 1);
}

void vps_jw_bytes(VpsJw *w, const char *k, const uint8_t *b, size_t n)
{
	key(w, k);
	put(w, "[", 1);
	for(size_t i = 0; i < n; i++)
	{
		char t[8];
		snprintf(t, sizeof(t), i ? ",%u" : "%u", b[i]);
		puts_(w, t);
	}
	put(w, "]", 1);
}

char *vps_jw_end(VpsJw *w)
{
	put(w, "}", 1);
	return w->buf;
}

void vps_jw_send(VpsJw *w)
{
	char *s = vps_jw_end(w);
	if(s) vps_send_json(s);
	free(s);
}

bool vps_hex_decode(const char *hex, uint8_t *out, size_t out_size, size_t *written)
{
	size_t n = hex ? strlen(hex) : 0;
	if(n % 2 || n / 2 > out_size) return false;
	for(size_t i = 0; i < n / 2; i++)
	{
		int v = 0;
		for(int k = 0; k < 2; k++)
		{
			char h = (char)tolower((unsigned char)hex[i * 2 + k]);
			int d = isdigit((unsigned char)h) ? h - '0' : (h >= 'a' && h <= 'f') ? h - 'a' + 10 : -1;
			if(d < 0) return false;
			v = v * 16 + d;
		}
		out[i] = (uint8_t)v;
	}
	if(written) *written = n / 2;
	return true;
}

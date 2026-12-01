# Pulse community stats server

A Cloudflare Worker (`src/index.js`) in front of a D1 (SQLite) database (`schema.sql`). It receives the opt-in, anonymous game-session summaries from Pulse and answers "how does this game run on PCs like mine?".

| Endpoint | What it does |
|---|---|
| `POST /v1/report` | Stores one session summary. Repeats on the same day for the same game are merged. |
| `GET /v1/stats?game=&gpu=&ram=` | Smooth-% and most common problem for the same GPU, similar RAM and everyone. Groups under 3 PCs are hidden. |
| `POST /v1/delete` | Removes everything sent by one random install number. |

The Worker never reads the client IP address, and request logging (observability) is turned off.

## Deploy

```
npm install
npx wrangler login --scopes account:read user:read workers:write workers_scripts:write d1:write
npx wrangler d1 create pulse-community        # put the id into wrangler.toml
npm run schema
npm run deploy
```

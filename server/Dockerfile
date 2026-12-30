# Stage 1: TypeScript Typecheck & Zero-Dependency JS Compilation
FROM node:22-alpine AS builder

WORKDIR /build

COPY package.json package-lock.json tsconfig.json ./
RUN npm ci --no-audit --no-fund

COPY src ./src
COPY test ./test
RUN npm run typecheck && npm run build

# Stage 2: Minimal Production Runtime (Zero node_modules, < 30MB RSS)
FROM node:22-alpine AS runtime

WORKDIR /app
ENV NODE_ENV=production \
    TCP_ADDR=0.0.0.0:19100 \
    HTTP_ADDR=0.0.0.0:19101 \
    VOICE_UDP_ADDR=0.0.0.0:19104 \
    TICK_MS=66 \
    LOAD_TIMEOUT_MS=105000 \
    HEARTBEAT_TIMEOUT_MS=75000

COPY package.json ./
COPY --from=builder /build/dist ./dist
COPY assets/balance_base_catalog.json ./assets/

USER node

EXPOSE 19100 19101 19104/udp

HEALTHCHECK --interval=15s --timeout=3s --start-period=5s --retries=3 \
  CMD node -e "const h=require('node:http'),a=(process.env.HTTP_ADDR||'127.0.0.1:19101').trim(),i=a.lastIndexOf(':'),rh0=i>=0?a.slice(0,i).trim():'127.0.0.1',rh=(rh0.startsWith('[')&&rh0.endsWith(']'))?rh0.slice(1,-1):rh0,p=Number(i>=0?a.slice(i+1):a)||19101,host=(!rh||rh==='0.0.0.0')?'127.0.0.1':(rh==='::'?'::1':rh),r=h.get({host,port:p,path:'/healthz',timeout:2500},s=>{s.resume();process.exit(s.statusCode===200?0:1);});r.on('timeout',()=>{r.destroy();process.exit(1);});r.on('error',()=>process.exit(1));"

CMD ["node", "dist/src/index.js"]

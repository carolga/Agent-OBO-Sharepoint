FROM node:22-alpine AS build
WORKDIR /app
ARG VITE_TENANT_ID
ARG VITE_BROWSER_CLIENT_ID
ARG VITE_API_SCOPE
ENV VITE_TENANT_ID=$VITE_TENANT_ID
ENV VITE_BROWSER_CLIENT_ID=$VITE_BROWSER_CLIENT_ID
ENV VITE_API_SCOPE=$VITE_API_SCOPE
COPY src/Underwriting.Web/package*.json ./
RUN npm ci
COPY src/Underwriting.Web/ ./
RUN node -e "for (const key of ['VITE_TENANT_ID','VITE_BROWSER_CLIENT_ID','VITE_API_SCOPE']) if (!process.env[key]) throw new Error('Missing ' + key)"
RUN npm run build

FROM nginx:1.27-alpine
COPY infra/bicep/ui/default.conf.template /etc/nginx/templates/default.conf.template
COPY --from=build /app/dist /usr/share/nginx/html
EXPOSE 8080

-- fnox provider: OpenBao KV v2. A person logs in with OIDC; anything unattended
-- (CI, a pod, an agent) logs in with the mise AppRole.
--
-- fnox's built-in `vault` provider shells out to a `vault` CLI, which this repo
-- does not pin (OpenBao's is `bao`), and reads `<path>#<field>` under one fixed
-- mount. This talks to the HTTP API directly, the same two calls
-- components/bao.ts makes: a login, then `<mount>/data/<path>`.
--
-- A reference is the `ref+openbao://` value it replaces, minus the scheme:
--
--   AWS_ACCESS_KEY_ID = { provider = "openbao", value = "secrets/apps/pulumi/state-s3#username" }
--
-- The first path segment is the KV v2 mount. The field after `#` takes an
-- optional leading `/` (vals' `#/username` form). With no field, the whole
-- secret comes back as JSON, for a secret's `json_path`.
--
-- Credentials, first match wins:
--   1. BAO_TOKEN (or VAULT_TOKEN) from the environment: the break-glass path.
--      `eval "$(bootstrap/openbao/pulumi-env.sh)"` exports VAULT_TOKEN, so it
--      works here as-is. For Pulumi itself also `export BAO_TOKEN=$VAULT_TOKEN`:
--      fnox injects the sops BAO_ROLE_ID/BAO_SECRET_ID over the pair that
--      script exports, and components/bao.ts prefers BAO_TOKEN to either.
--   2. OIDC, when a person is at the keyboard: the token `bao login` left in
--      its token helper (~/.vault-token) while it is still valid and was
--      issued for the wanted role, otherwise a fresh
--      `bao login -method=oidc role=<role>`, which opens a browser and stores
--      the new token there. One browser login then lasts the token's TTL (8h)
--      across every `fnox exec`, not one per command. The role is
--      FNOX_BAO_OIDC_ROLE, default `admin`: the only human role whose policy
--      reads these secrets (components/openbao/oidc.ts).
--   3. AppRole, when nobody is: options.role_id / options.secret_id, which
--      fnox.toml points at the BAO_ROLE_ID / BAO_SECRET_ID secrets (sops).
--
-- Which of 2 and 3 applies: FNOX_BAO_AUTH=oidc|approle decides when set.
-- Otherwise it is AppRole wherever a browser login cannot happen: CI (`CI`),
-- any pod (`KUBERNETES_SERVICE_HOST`: the Pulumi workspaces, agentboard,
-- paseo) and a Claude Code session on a laptop (`CLAUDECODE`). Everywhere else
-- it is OIDC.
--
-- Only this provider's login changes with the method. BAO_ROLE_ID and
-- BAO_SECRET_ID are still injected into the command either way, because
-- Pulumi's own client (components/bao.ts) and vals log in with them.
local fnox = require("fnox")
local cmd = require("fnox.cmd")
local http = require("fnox.http")
local json = require("fnox.json")

local function address(ctx)
  local addr = ctx.options.address
  if not addr or addr == "" then
    error("OpenBao address is not set. BAO_ADDR comes from .config/mise.toml; run fnox under mise (`mise x -- fnox ...`)")
  end
  -- BAO_ADDR renders as `https://bao.equestria.` when ROOT_DOMAIN is empty,
  -- i.e. when scripts/private-name could not decrypt it from .config/fnox.toml.
  if addr:match("%.$") then
    error("BAO_ADDR is `" .. addr .. "`: ROOT_DOMAIN is empty, so fnox has no age identity for [providers.age] (.config/fnox.toml)")
  end
  return (addr:gsub("/+$", ""))
end

local function trim(text)
  return (text or ""):gsub("^%s+", ""):gsub("%s+$", "")
end

local function auth_method()
  local chosen = os.getenv("FNOX_BAO_AUTH")
  if chosen and chosen ~= "" then
    if chosen ~= "oidc" and chosen ~= "approle" then
      error("FNOX_BAO_AUTH must be `oidc` or `approle`, got `" .. chosen .. "`")
    end
    return chosen
  end
  for _, name in ipairs({ "CI", "KUBERNETES_SERVICE_HOST", "CLAUDECODE" }) do
    local value = os.getenv(name)
    if value and value ~= "" then return "approle" end
  end
  return "oidc"
end

-- The OIDC role to log in as. The auth method's default role is `family`, whose
-- `viewer` policy reads none of the secrets fnox.toml names, so a login that
-- names no role "succeeds" and then every read is a 403.
local function oidc_role()
  local role = os.getenv("FNOX_BAO_OIDC_ROLE")
  if role and role ~= "" then return role end
  return "admin"
end

-- The role a token was issued under by the OIDC method, or nil when the token
-- is invalid, expired, or came from somewhere else.
local function token_role(addr, token)
  local resp = http.get(addr .. "/v1/auth/token/lookup-self", {
    headers = { ["X-Vault-Token"] = token },
  })
  if not resp.ok then return nil end
  local body = json.decode(resp.body)
  local meta = body and body.data and body.data.meta
  return type(meta) == "table" and meta.role or nil
end

-- `bao print token` is the token helper's stored token (~/.vault-token).
local function stored_token()
  local result = cmd.run({ "bao", "print", "token" })
  if not result.ok then return "" end
  return (trim(result.stdout))
end

local function oidc_login(addr)
  local role = oidc_role()
  local token = stored_token()
  -- A stored token from another role (a plain `bao login -method=oidc` gives
  -- `family`) is valid but reads nothing, so it is replaced, not reused.
  if token ~= "" and token_role(addr, token) == role then return token end
  -- `-no-print` keeps the token off stdout; the token helper stores it.
  local result = cmd.run({ "bao", "login", "-address=" .. addr, "-method=oidc", "-no-print", "role=" .. role })
  if not result.ok then
    fnox.auth_error("OIDC login to " .. addr .. " as role `" .. role .. "` failed (FNOX_BAO_AUTH=approle uses the AppRole instead): " .. trim(result.stderr))
  end
  token = stored_token()
  if token == "" then
    error("`bao login -method=oidc` succeeded but stored no token (is a token helper configured that `bao print token` cannot read?)")
  end
  return token
end

local function approle_login(ctx, addr)
  local role_id, secret_id = ctx.options.role_id, ctx.options.secret_id
  if not role_id or role_id == "" or not secret_id or secret_id == "" then
    fnox.auth_error("no OpenBao credentials: set BAO_TOKEN, or make BAO_ROLE_ID/BAO_SECRET_ID resolve (age-encrypted in .config/fnox.toml; needs an age identity)")
  end
  local resp = http.post(addr .. "/v1/auth/approle/login", json.encode({ role_id = role_id, secret_id = secret_id }), {
    headers = { ["Content-Type"] = "application/json" },
  })
  if not resp.ok then
    fnox.auth_error("AppRole login to " .. addr .. " failed: " .. resp.status .. " " .. resp.body)
  end
  local body = json.decode(resp.body)
  local client_token = body and body.auth and body.auth.client_token
  if not client_token then
    error("AppRole login returned no client_token")
  end
  return client_token
end

local function login(ctx, addr)
  for _, name in ipairs({ "BAO_TOKEN", "VAULT_TOKEN" }) do
    local token = os.getenv(name)
    if token and token ~= "" and not token:match("^ref%+") then
      return token
    end
  end
  if auth_method() == "oidc" then
    return oidc_login(addr)
  end
  return approle_login(ctx, addr)
end

local function split_ref(ref)
  local path, field = ref:match("^([^#]+)#?/?(.*)$")
  local mount, rest = (path or ""):match("^([^/]+)/(.+)$")
  if not mount then
    error("openbao reference must be `<mount>/<path>#<field>`, got `" .. ref .. "`")
  end
  return mount, rest, field
end

-- Returns the secret's data table, or nil when it does not exist.
local function read(addr, token, mount, path)
  local resp = http.get(addr .. "/v1/" .. mount .. "/data/" .. path, {
    headers = { ["X-Vault-Token"] = token },
  })
  if resp.status == 404 then return nil end
  if resp.status == 403 then
    error("permission denied reading " .. mount .. "/" .. path .. ": the token's policy does not cover it. With OIDC that is the role (FNOX_BAO_OIDC_ROLE, default `admin`); FNOX_BAO_AUTH=approle uses the AppRole instead")
  end
  if not resp.ok then
    error("reading " .. mount .. "/" .. path .. " failed: " .. resp.status .. " " .. resp.body)
  end
  local body = json.decode(resp.body)
  return body and body.data and body.data.data
end

local function pick(data, field)
  if data == nil then return nil end
  if field == "" then return json.encode(data) end
  local value = data[field]
  if type(value) == "table" then return json.encode(value) end
  return value
end

return {
  get = function(ctx, ref)
    local addr = address(ctx)
    local mount, path, field = split_ref(ref)
    return pick(read(addr, login(ctx, addr), mount, path), field)
  end,

  -- One login, and one read per distinct path, for the whole batch.
  get_batch = function(ctx, refs)
    local addr = address(ctx)
    local token = login(ctx, addr)
    local secrets, values = {}, {}
    for _, ref in ipairs(refs) do
      local mount, path, field = split_ref(ref)
      local key = mount .. "/" .. path
      if secrets[key] == nil then
        secrets[key] = read(addr, token, mount, path) or false
      end
      values[ref] = pick(secrets[key] or nil, field)
    end
    return values
  end,

  test = function(ctx)
    local addr = address(ctx)
    local resp = http.get(addr .. "/v1/auth/token/lookup-self", {
      headers = { ["X-Vault-Token"] = login(ctx, addr) },
    })
    if not resp.ok then
      error("token lookup failed: " .. resp.status .. " " .. resp.body)
    end
  end,
}

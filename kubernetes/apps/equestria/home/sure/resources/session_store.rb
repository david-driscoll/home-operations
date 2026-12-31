# frozen_string_literal: true

# Estate override, mounted into Sure's config/initializers by ../helmrelease.yaml.
#
# Keeps the Rails session in Rails.cache (Valkey, via REDIS_URL) instead of the
# cookie. Sure puts the whole OIDC ID token in session[:id_token_hint], which
# with OmniAuth's login state overflows the 4096-byte cookie limit: sign-in
# then fails with ActionDispatch::Cookies::CookieOverflow (HTTP 500).
#
# Flux substitutes variables in this file: never write a dollar-brace here.
require "action_dispatch/middleware/session/cache_store"
require "digest/sha2"

# The cache store marshals the session, so symbol keys inside nested hashes
# survive a request. The cookie store it replaces serialized to JSON and
# returned strings, and Sure is written against that. Round-trip through JSON so
# what Sure reads back does not change.
class EstateCacheSessionStore < ActionDispatch::Session::CacheStore
  def write_session(req, sid, session, options)
    session = ActiveSupport::JSON.decode(ActiveSupport::JSON.encode(session)) if session
    super(req, sid, session, options)
  end
end

# The cookie keeps its name: an old cookie-store value is just an unknown
# session id, so it gets a fresh session. expire_after is the lifetime of both
# the cookie and the Valkey entry, renewed by each request that uses the session.
Rails.application.config.session_store EstateCacheSessionStore,
  key: defined?(Sure::SESSION_COOKIE_KEY) ? Sure::SESSION_COOKIE_KEY : "_sure_session",
  expire_after: 30.days

# Sure's CSP nonce is the session id, printed into every page and header. With
# a server-side store that id is the whole value of the httponly cookie, so
# publish a digest of it instead: still one stable nonce per session.
Rails.application.config.content_security_policy_nonce_generator = lambda do |request|
  sid = request.session.id.to_s
  sid.empty? ? sid : Digest::SHA256.hexdigest("csp-nonce:" + sid)[0, 32]
end

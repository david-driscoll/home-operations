# frozen_string_literal: true

# SPDX-License-Identifier: AGPL-3.0-only
#
# Estate patch, mounted into sure-worker's config/initializers by
# ../helmrelease.yaml. REMOVE IT once the deployed Sure handles the redirect
# itself (https://github.com/we-promise/sure/issues/5221).
#
# The SimpleFIN Bridge answers a slow GET /accounts with 307 "Response not ready
# yet" and expects the same request again. Sure turns redirect following off as
# an SSRF guard (we-promise/sure#4194), so the whole sync fails. This follows
# those redirects by hand, to the same scheme, host and port only, re-checking
# every hop with Sure's own guard. Anything else gets Sure's usual failure.
#
# A much reduced version of https://github.com/we-promise/sure/pull/6638 by
# AeromXundes (Sure is AGPL-3.0). Sure's get_accounts is not copied: it runs
# unchanged, and only the HTTP GET underneath it learns to follow.
#
# Never log a URL or a Location here: they can carry the access credentials.
# Flux substitutes variables in this file: never write a dollar-brace here.
require "uri"

module EstateSimplefinRedirects
  STATUSES = [ 301, 302, 303, 307, 308 ].freeze
  # The Bridge allows about 24 /accounts requests a day, so both are small. A
  # sync normally makes two calls (discovery, then transactions).
  FOLLOWS_PER_CALL = 4
  FOLLOWS_PER_SYNC = 6
  # Seconds from a call's first redirect after which no new hop is started.
  TIME_BUDGET = 360
  # Seconds before each hop. The Bridge usually holds a request 45-80 s before
  # redirecting but sometimes redirects at once, so the pause grows.
  WAITS = [ 5, 10, 20, 30 ].freeze
  CONTEXT = :estate_simplefin_redirects

  Call = Struct.new(:provider, :followed, :deadline, :attempt)

  # Prepended to Provider::Simplefin. Marks that a get_accounts call is running,
  # so no other request is touched.
  module Calls
    # One provider object serves one item for one sync job, so this counts per sync.
    attr_accessor :estate_follows

    def get_accounts(access_url, **options)
      previous = Thread.current[CONTEXT]
      Thread.current[CONTEXT] = Call.new(self, 0, nil, 0)
      super
    ensure
      Thread.current[CONTEXT] = previous
    end

    private
      def guarded_request_options(url, attempt: 0)
        call = Thread.current[CONTEXT]
        call.attempt = attempt if call
        super
      end
  end

  # Prepended to Provider::Simplefin's singleton class, under HTTParty's get.
  module Requests
    def get(url, options = {}, &block)
      response = super
      call = Thread.current[CONTEXT]
      return response unless call && options[:follow_redirects] == false

      current = url
      while STATUSES.include?(response.code)
        target = EstateSimplefinRedirects.same_origin_target(current, response.headers["location"])
        wait = EstateSimplefinRedirects.next_wait(call, response.code, target)
        break unless wait

        sleep(wait)
        # Runs Sure's address check again and re-pins the connection.
        guarded = call.provider.send(:guarded_request_options, target, attempt: call.attempt)
        response = super(target, options.merge(guarded), &block)
        current = target
      end
      response
    end
  end

  class << self
    # The absolute URL to follow, carrying this connection's own credentials, or
    # nil unless scheme, host and port are all unchanged.
    def same_origin_target(current_url, location)
      location = location.to_s.strip
      return if location.empty?

      current = URI.parse(current_url)
      target = URI.join(current, location)
      return unless target.is_a?(URI::HTTP) && target.scheme == current.scheme &&
        target.host.to_s.casecmp?(current.host.to_s) && target.port == current.port
      return if target.userinfo && !current.userinfo

      target.userinfo = current.userinfo if current.userinfo
      target.to_s
    rescue URI::Error, ArgumentError
      nil
    end

    # Counts the hop and returns how long to wait for it, or nil to give up.
    # Giving up hands the redirect back to Sure, which fails the sync as before.
    def next_wait(call, status, target)
      wait = WAITS[call.followed] || WAITS.last
      now = Process.clock_gettime(Process::CLOCK_MONOTONIC)
      call.deadline ||= now + TIME_BUDGET
      used = call.provider.estate_follows.to_i

      reason =
        if target.nil? then "no usable same-origin Location"
        elsif call.followed >= FOLLOWS_PER_CALL then "#{FOLLOWS_PER_CALL} redirects for one request"
        elsif used >= FOLLOWS_PER_SYNC then "#{FOLLOWS_PER_SYNC} redirects for one sync"
        elsif now + wait >= call.deadline then "#{TIME_BUDGET}s time budget"
        end
      if reason
        Rails.logger.warn("[estate-simplefin-redirects] not following #{status}: #{reason}")
        return
      end

      call.followed += 1
      call.provider.estate_follows = used + 1
      Rails.logger.info("[estate-simplefin-redirects] #{status}, data not ready; asking again in #{wait}s " \
        "(#{call.followed}/#{FOLLOWS_PER_CALL} for this request, #{used + 1}/#{FOLLOWS_PER_SYNC} for this sync)")
      wait
    end

    # Why the patch must not be applied to this Sure, or nil if it can be.
    def mismatch(klass)
      names = klass.constants(false) + klass.instance_methods(false) + klass.private_instance_methods(false)
      if names.any? { |name| name.to_s.match?(/redirect/i) }
        "upstream now handles redirects; remove this patch"
      elsif !klass.private_method_defined?(:guarded_request_options) ||
          klass.instance_method(:guarded_request_options).parameters != [ [ :req, :url ], [ :key, :attempt ] ]
        "guarded_request_options changed"
      elsif !klass.method_defined?(:get_accounts) ||
          klass.instance_method(:get_accounts).parameters.first != [ :req, :access_url ] ||
          klass.instance_method(:get_accounts).parameters.drop(1).any? { |type, _| type != :key }
        "get_accounts changed"
      elsif !klass.respond_to?(:get)
        "HTTP client changed"
      end
    end

    def install
      klass = Provider::Simplefin
      return if klass <= Calls

      if (reason = mismatch(klass))
        Rails.logger.warn("[estate-simplefin-redirects] SKIPPED: #{reason}")
      else
        klass.singleton_class.prepend(Requests)
        klass.prepend(Calls)
        Rails.logger.info("[estate-simplefin-redirects] applied to Provider::Simplefin")
      end
    # A renamed or removed class must not stop Sure from booting.
    rescue StandardError, LoadError => e
      Rails.logger.warn("[estate-simplefin-redirects] SKIPPED: #{e.class}")
    end
  end
end

# Provider::Simplefin is autoloaded, so hook it once the app can load it.
Rails.application.config.to_prepare { EstateSimplefinRedirects.install }

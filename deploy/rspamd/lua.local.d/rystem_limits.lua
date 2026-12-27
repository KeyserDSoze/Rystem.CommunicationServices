-- rspamd stops reading the links of a message at max_urls, so whatever comes after would be accepted unjudged. A
-- message that reaches it is refused instead (specification 015, ADR 0280).
local options = rspamd_config:get_all_opt('options')
local most = tonumber(options and options.max_urls) or 0

if most > 0 then
  rspamd_config:register_symbol({
    name = 'RYSTEM_TOO_MANY_LINKS',
    type = 'prefilter',
    callback = function(task)
      local links = task:get_urls(true)
      if links and #links >= most then
        task:set_pre_result('reject', 'too many links', 'rystem_limits')
        return true
      end
    end,
  })
end

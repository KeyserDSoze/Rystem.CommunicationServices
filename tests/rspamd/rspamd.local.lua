-- For the tests against a real rspamd (015-AC-30): a check that waits for longer than rspamd's own default of 8 s
-- allows, as a slow DNS blocklist would, and only for the message that asks for it.
rspamd_config.TEST_SLOW_LIST = {
  callback = function(task)
    if task:get_subject() == 'Slow list' then
      task:add_timer(9.0, function(t) t:insert_result('TEST_SLOW_LIST', 1.0) end)
    end
  end,
  score = 100.0,
}

# Of the built-in filters, only those that judge the content itself.
filters = "chartable,regexp";
# No message is kept for a history.
history_rows = 0;
# More than 100,000 different links are refused (lua.local.d/rystem_limits.lua): reading stops there, which also
# bounds the memory they take. The rules in Lua, where the lists of links are, see all that is read (1,024 unless
# said otherwise).
max_urls = 100001;
max_lua_urls = 100001;
# At this limit rspamd answers "no action" with what it has so far. The platform waits 15 s at most.
task_timeout = 20s;

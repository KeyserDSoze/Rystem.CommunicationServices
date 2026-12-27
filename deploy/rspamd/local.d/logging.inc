# One line for each message, with nothing of its content or its addresses.
type = "console";
level = "notice";
log_re_cache = false;
log_format =<<EOD
$if_user{organization: $, }action: $action, score: $scores, symbols: [$symbols_scores], len: $len, time: $time_real, dns req: $dns_req
EOD

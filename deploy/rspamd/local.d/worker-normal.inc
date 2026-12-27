# The only worker: it answers POST /checkv2 and GET /ping. It has no password: keep it on a private network.
bind_socket = "*:11333";
count = 2;
allow_file_and_shm_inputs = false;

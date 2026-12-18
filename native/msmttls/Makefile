CFLAGS ?= -O2
CFLAGS += -std=c11 -Wall -Wextra -Werror -fPIC
LDLIBS = -lssl -lcrypto

all: libmsmttls.so

libmsmttls.so: msmttls.c msmttls.h
	$(CC) $(CFLAGS) -shared -Wl,-soname,libmsmttls.so -o $@ msmttls.c $(LDLIBS)

test_msmttls: test_msmttls.c libmsmttls.so
	$(CC) $(CFLAGS) -Wno-deprecated-declarations -o $@ test_msmttls.c -L. -lmsmttls $(LDLIBS) -Wl,-rpath,'$$ORIGIN'

# Runs the native tests with whatever OpenSSL configuration the environment selects (OPENSSL_CONF).
test: test_msmttls
	./test_msmttls

clean:
	rm -f libmsmttls.so test_msmttls

.PHONY: all test clean

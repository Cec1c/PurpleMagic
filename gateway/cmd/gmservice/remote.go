package main

import (
	"context"
	"errors"
	"net"
	"net/http"
	"time"

	"dnf90.local/gateway/internal/servicehttp"
	"dnf90.local/gateway/internal/services/gmtool"
)

func runRemote(ctx context.Context, c config, peer *servicehttp.Client) error {
	s, err := gmtool.NewRemoteConsole(gmtool.Config{Password: c.LoginKeySHA256, LoginKeySHA256: c.LoginKeySHA256, SessionStorePath: c.SessionStorePath})
	if err != nil {
		return err
	}
	server := &http.Server{Handler: s.ExternalHandlerContext(ctx, c.WebRoot, c.PublicOrigin, peer, nil), ReadHeaderTimeout: 5 * time.Second, ReadTimeout: 30 * time.Second, WriteTimeout: 45 * time.Second, IdleTimeout: 60 * time.Second, MaxHeaderBytes: 16 << 10}
	listener, err := net.Listen("tcp", c.Listen)
	if err != nil {
		return errors.New("remote console listener unavailable")
	}
	done := make(chan error, 1)
	go func() { done <- server.Serve(listener) }()
	select {
	case <-ctx.Done():
	case err = <-done:
	}
	stop, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	defer server.Close()
	server.Shutdown(stop)
	if errors.Is(err, http.ErrServerClosed) {
		return nil
	}
	return err
}

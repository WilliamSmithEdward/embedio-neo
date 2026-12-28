module embedio-neo-quic-prototype-peer

go 1.26.0

// The Go release the peer Dockerfile builds with; vulnerability scanners read the
// standard library version from this line.
toolchain go1.27.2

require (
	github.com/quic-go/qpack v0.6.0
	github.com/quic-go/quic-go v0.67.0
)

require (
	golang.org/x/crypto v0.60.0 // indirect
	golang.org/x/net v0.64.0 // indirect
	golang.org/x/sys v0.50.0 // indirect
)

# Writes a traceback to standard error and exits with 3.
import sys

sys.stderr.write("Traceback (most recent call last):\n")
sys.stderr.write("KeyError: 'price'\n")
sys.exit(3)

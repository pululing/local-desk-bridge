import os
import sys

here = os.path.dirname(os.path.abspath(__file__))
site_pkgs = os.path.join(here, "mitm-venv", "Lib", "site-packages")
if os.path.isdir(site_pkgs) and site_pkgs not in sys.path:
    sys.path.insert(0, site_pkgs)

from mitmproxy.tools.main import mitmdump

sys.argv[0] = "mitmdump"
sys.exit(mitmdump())
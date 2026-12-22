function secureMain(config,data,node,group) {

  if (!Array.isArray(config.proxies) || config.proxies.filter(p => p.name === node).length !== 1 ||
      config.proxies.some(p => p.name === group) ||
      (config['proxy-groups'] || []).some(g => g.name === node))
    throw new Error('Selected node missing or ambiguous');
  if (!data.chainPin && config.proxies.some(p => p.name === node && p['dialer-proxy']))
    throw new Error('Unexpected nested exit');
  if (data.chainPin) {
    const exit = (config.proxies || []).find(p => p.name === data.chainPin.node);
    const frontName = data.chainPin.front;
    const frontGroup = data.chainPin.frontGroup;
    if (frontName) {
      const members = frontGroup ? frontGroup.proxies : [frontName];
      const front = config.proxies.filter(p => p !== exit);
      if (!exit || exit['dialer-proxy'] !== frontName || front.length !== members.length ||
          new Set(front.map(p => p.name)).size !== members.length ||
          front.some(p => !members.includes(p.name) || p['dialer-proxy']))
        throw new Error('Chain direction changed: refuse configuration');
      if (frontGroup) {
        config['proxy-groups'] = (config['proxy-groups'] || []).filter(g => g.name !== frontName);
        config['proxy-groups'].push(frontGroup);
      }
    } else if (config.proxies.length !== 1 || !exit || 'dialer-proxy' in exit) {
      throw new Error('Single static exit changed: refuse configuration');
    }
    if (data.chainPin.staticExit) {
      const {type, server, port, tls} = data.chainPin.staticExit;
      if (exit.type !== type || exit.server !== server || exit.port !== port ||
          Boolean(exit.tls) !== tls || (type === 'socks5' && exit.udp !== false))
        throw new Error('Static exit changed: refuse configuration');
    }
  }
  // Also runs when the native client reapplies an updated subscription.
  for (const field of ['listeners','tunnels']) {
    const entries = config[field] || [];
    if (!Array.isArray(entries)) throw new Error('Invalid additional ingress');
    for (let entry of entries) {
      if (field === 'tunnels' && typeof entry === 'string') {
        const parts = entry.split(',');
        if (parts.length !== 4) throw new Error('Unknown tunnel syntax');
        entry = {network:parts[0].split('/'),address:parts[1],proxy:parts[3]};
      }
      if (!entry || entry.proxy !== group || ['rule','rules','sub-rules'].some(k => k in entry))
        throw new Error('Additional ingress can bypass pinned routing; review source');
      if (field === 'listeners') {
        if (!['http','socks','mixed'].includes(entry.type) || !['127.0.0.1','::1'].includes(entry.listen))
          throw new Error('Additional listener must be a reviewed loopback proxy');
      } else {
        const network = typeof entry.network === 'string' ? [entry.network] : entry.network;
        if (!/^(?:127\.0\.0\.1|\[::1\]):[0-9]+$/.test(entry.address || '') ||
            !Array.isArray(network) || !network.length || network.some(n => !['tcp','udp'].includes(n)))
          throw new Error('Additional tunnel must use reviewed loopback routing');
      }
    }
  }
  config.mode = 'rule';
  config['geodata-mode'] = true;
  // Process rules need process lookup. PyYAML may decode an upstream bare
  // `off` as false; always publish Mihomo's explicit, supported strict mode.
  config['find-process-mode'] = 'strict';
  // Keep existing groups untouched: this project only guarantees that its own pinned
  // group has no DIRECT/REJECT. Rebuilding every subscription-owned group would
  // rewrite structure the user did not authorize changing.
  config['proxy-groups'] = (config['proxy-groups'] || []).filter(g => g.name !== group && !(data.chainPin && g.name === 'Chain-Exit'));
  config['proxy-groups'].push({name:group,type:'select',proxies:[node]});
  config['rule-providers'] = config['rule-providers'] || {};
  for (const provider of Object.values(config['rule-providers'])) if (provider.type === 'http') provider.proxy = group;
  for (const provider of Object.values(config['proxy-providers'] || {})) if (provider.type === 'http') provider.proxy = group;
  config['rule-providers']['ACL-LocalAreaNetwork'] = {type:'inline',behavior:'classical',payload:data.legacyLan};
  config['rule-providers']['strict-cn-domain'] = {type:'inline',behavior:'domain',payload:data.domains};
  config['rule-providers']['strict-cncidr'] = {type:'inline',behavior:'ipcidr',payload:data.ips};
  config['rule-providers']['strict-private-domain'] = {type:'inline',behavior:'domain',payload:data.privateDomains};
  config['rule-providers']['strict-lancidr'] = {type:'inline',behavior:'ipcidr',payload:data.lanCidrs};
  Object.assign(config['rule-providers'],data.lanProviderOverrides);
  delete config['prepend-rules']; delete config['append-rules'];
  delete config.hosts;
  delete config['geo-auto-update'];
  delete config['geo-update-interval'];
  delete config['geox-url'];
  delete config['sub-rules'];
  config.rules = [
    ...data.lan,
    'RULE-SET,strict-private-domain,DIRECT',
    'RULE-SET,strict-lancidr,DIRECT,no-resolve',
    'IP-CIDR6,::/0,REJECT,no-resolve',
    ...data.claudeProcesses.map(p => 'PROCESS-NAME,'+p+','+group),
    ...data.claudeIpv4.map(ip => 'IP-CIDR,'+ip+','+group+',no-resolve'),
    ...data.claude.map(d => 'DOMAIN-SUFFIX,'+d+','+group),
    ...data.extraSuffix.map(d => 'DOMAIN-SUFFIX,'+d+','+group),
    ...data.extraExact.map(d => 'DOMAIN,'+d+','+group),
    'DOMAIN,servd-anthropic-website.b-cdn.net,'+group,
    'DOMAIN,challenges.cloudflare.com,'+group,
    ...((data.tempDirect && Array.isArray(data.tempDirect.rules)) ? data.tempDirect.rules : []),
    'GEOSITE,geolocation-!cn,'+group,
    'RULE-SET,strict-cn-domain,DIRECT',
    'RULE-SET,strict-cncidr,DIRECT,no-resolve',
    'GEOIP,CN,DIRECT,no-resolve',
    'MATCH,'+group
  ];
  if (data.chainPin && data.chainPin.staticExit) {
    // Mihomo skips TCP-only destinations for UDP. Preserve the rule order with
    // an explicit rejection before each overseas match and before the default.
    config.rules = config.rules.flatMap(rule => {
      const [type, target, policy, ...flags] = rule.split(',');
      if (type === 'MATCH') return ['NETWORK,udp,REJECT', rule];
      if (policy === group) return ['AND,((NETWORK,udp),('+[type, target, ...flags].join(',')+')),REJECT', rule];
      return [rule];
    });
  }
  const overseas = ['https://1.1.1.1/dns-query#'+group,'https://8.8.8.8/dns-query#'+group];
  const domestic = ['https://223.5.5.5/dns-query#DIRECT','https://223.6.6.6/dns-query#DIRECT'];
  const policy = {};
  for (const d of [...data.claude,...data.extraSuffix]) policy['+.'+d] = overseas;
  for (const d of data.extraExact) policy[d] = overseas;
  policy['rule-set:strict-private-domain'] = ['system'];
  policy['challenges.cloudflare.com'] = overseas;
  policy['servd-anthropic-website.b-cdn.net'] = overseas;
  policy['+.lan'] = ['system']; policy['+.local'] = ['system'];
  if (data.tempDirect && Array.isArray(data.tempDirect.dnsPolicyDomains)) {
    for (const d of data.tempDirect.dnsPolicyDomains) if (!(d in policy)) policy[d] = domestic;
  }
  policy['geosite:geolocation-!cn'] = overseas;
  policy['rule-set:strict-cn-domain'] = domestic;
  const fakeIpFilter = ['rule-set:strict-private-domain','*.lan','+.local','localhost'];
  if (data.tempDirect && Array.isArray(data.tempDirect.fakeIpFilter)) {
    for (const f of data.tempDirect.fakeIpFilter) if (!fakeIpFilter.includes(f)) fakeIpFilter.push(f);
  }
  config.dns = {
    enable:true,listen:'127.0.0.1:5334',ipv6:false,
    'enhanced-mode':'fake-ip','fake-ip-range':'198.18.0.1/16',
    'fake-ip-filter':fakeIpFilter,
    'default-nameserver':['223.5.5.5','223.6.6.6'],
    'proxy-server-nameserver':domestic,
    nameserver:overseas,'nameserver-policy':policy,
    'direct-nameserver':domestic,'direct-nameserver-follow-policy':false,
    'respect-rules':true,'use-system-hosts':false,'use-hosts':false
  };
  config.ipv6 = false;
  if (data.chainNodeDns) config.dns['proxy-server-nameserver-policy'] = data.chainNodeDns;
  const rawMtu = config.tun && config.tun.mtu;
  const tunMtu = Number.isInteger(rawMtu) && rawMtu > 0 ? { mtu: rawMtu } : {};
  config.tun = {
    enable:true,stack:'mixed',
    'auto-route':true,'auto-detect-interface':true,'strict-route':true,
    'dns-hijack':['any:53','tcp://any:53'],
    'inet6-address':[],
    ...tunMtu
  };
  const skipDomain = ['+.lan','+.local'];
  if (data.tempDirect && Array.isArray(data.tempDirect.skipSniffDomains)) {
    for (const d of data.tempDirect.skipSniffDomains) if (!skipDomain.includes(d)) skipDomain.push(d);
  }
  config.sniffer = {
    enable:true,'force-dns-mapping':true,'parse-pure-ip':true,'override-destination':true,
    sniff:{TLS:{ports:[443,8443]},HTTP:{ports:[80,'8080-8880'],'override-destination':true},QUIC:{ports:[443,8443]}},
    'skip-domain':skipDomain
  };
  // Block SVCB/HTTPS DNS questions in every configured resolver path.
  // Only real resolver URLs accept query flags. Special values such as "system"
  // or "dhcp://..." must be left untouched; appending "#disable-qtype-64=true"
  // turns them into an invalid server string and breaks private/LAN lookups.
  const blockTypes = server => {
    if (!/^(?:https?|tls|quic|h3):\/\//i.test(server)) return server;
    const split = server.indexOf('#');
    const address = split < 0 ? server : server.slice(0, split);
    const options = split < 0 ? [] : server.slice(split+1).split('&').filter(
      item => item && !/^disable-qtype-(64|65)(=|$)/i.test(item));
    return address + '#' + options.concat(['disable-qtype-64=true','disable-qtype-65=true']).join('&');
  };
  for (const key of ['default-nameserver','nameserver','fallback','proxy-server-nameserver','direct-nameserver']) {
    if (config.dns[key]) config.dns[key] = config.dns[key].map(blockTypes);
  }
  for (const section of ['nameserver-policy','proxy-server-nameserver-policy']) {
    for (const key of Object.keys(config.dns[section] || {})) {
      const value = config.dns[section][key];
      config.dns[section][key] = Array.isArray(value) ? value.map(blockTypes) : blockTypes(value);
    }
  }
  return config;
}
